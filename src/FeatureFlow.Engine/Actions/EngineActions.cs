using System.Globalization;
using System.Text;
using System.Text.Json;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model;
using FeatureFlow.Model.Yaml;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Validation;

namespace FeatureFlow.Engine.Actions;

/// <summary>
/// The engine actions, called by <c>RunActionAsync</c>. Each call runs against the providers the run uses and records what it
/// did; an action that cannot produce a trustworthy outcome raises an intervention instead of guessing.
/// </summary>
public sealed class EngineActions(ProviderSet providers, ActionOptions? options = null)
{
    readonly ActionOptions options = options ?? ActionOptions.Default;

    internal ProviderSet Providers => providers;

    internal ActionOptions Options => options;

    /// <summary>
    /// Runs one action. Its inputs were checked against the action's contract by the core before the call was
    /// made (<c>RunCore.StepSpec</c>). <paramref name="heartbeat"/> is called while the action polls. A
    /// configuration fault stops the step for a person (<see cref="Must{T}"/>); every other infrastructure error is thrown for
    /// Temporal to retry.
    /// </summary>
    public async Task<ActionResult> RunAsync(StepCall call, ActionScope scope, Action heartbeat, CancellationToken cancellationToken)
    {
        var run = new ActionRun(this, call, scope, heartbeat, cancellationToken)
        {
            Inputs = call.Inputs.ToDictionary(kv => kv.Key, kv => YamlWriter.ReadPlain(kv.Value), StringComparer.Ordinal),
        };
        if (Handler(call.What) is not { } handler)
            return ActionResult.CannotAnswer($"{call.What} has no handler in this engine", []);
        try
        {
            var result = await handler(run);
            await run.IndexEvidenceAsync();
            return result;
        }
        catch (ActionStop stop)
        {
            return new ActionResult(stop.Kind, null, stop.Message, TimeSpan.Zero, run.Events);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or System.Net.Sockets.SocketException or TimeoutException)
        {
            // A provider should return these as infrastructure errors; one that lets them escape is still retried, not
            // stopped for a person.
            throw new ActionInfrastructureException($"{call.What}: {e.GetType().Name}: {e.Message}");
        }
        catch (Exception e) when (e is not (ActionInfrastructureException or OperationCanceledException))
        {
            // A fault the action did not expect is not retried for ever: a person looks.
            return ActionResult.CannotAnswer($"{call.What} failed unexpectedly: {e.GetType().Name}: {e.Message}", run.Events);
        }
    }

    /// <summary>
    /// The handler of each action the engine carries out (<see cref="ActionHandling.Engine"/>), bound by the descriptor's name.
    /// <c>test.integration</c> is <c>test.run</c> across repositories.
    /// </summary>
    static readonly IReadOnlyDictionary<string, Func<ActionRun, Task<ActionResult>>> Handlers =
        new Dictionary<string, Func<ActionRun, Task<ActionResult>>>(StringComparer.Ordinal)
    {
        ["scm.catch_up"] = SourceControl.CatchUpAsync,
        ["scm.pull_request"] = SourceControl.PullRequestAsync,
        ["scm.merge"] = SourceControl.MergeAsync,
        ["scm.revert"] = SourceControl.RevertAsync,
        ["ci.checks"] = Waiting.ChecksAsync,
        ["wait.condition"] = Waiting.ConditionAsync,
        ["test.run"] = Testing.TestRunAsync,
        ["test.integration"] = Testing.IntegrationAsync,
        ["analysis.run"] = Testing.AnalysisAsync,
        ["repo.inspect"] = Testing.InspectAsync,
        ["artifact.validate"] = Validating.ValidateAsync,
        ["findings.record"] = FindingsActions.RecordAsync,
        ["findings.triage"] = FindingsActions.TriageAsync,
        ["delivery.report"] = Delivery.ReportAsync,
        ["artifact.import"] = Artifacts.ImportAsync,
        ["artifact.publish"] = Artifacts.PublishAsync,
        ["tracker.update"] = Tracker.UpdateAsync,
    };

    static readonly AsyncLocal<IReadOnlyDictionary<string, Func<ActionRun, Task<ActionResult>>>?> Extra = new();

    /// <summary>The actions this engine has a handler for.</summary>
    internal static IReadOnlyCollection<string> Handled => Handlers.Keys.Concat(Extra.Value?.Keys ?? []).ToHashSet(StringComparer.Ordinal);

    static Func<ActionRun, Task<ActionResult>>? Handler(string action) => Extra.Value?.GetValueOrDefault(action) ?? Handlers.GetValueOrDefault(action);

    /// <summary>
    /// Adds an action as one entry, its descriptor and its handler together, until the scope is disposed (both are
    /// <see cref="AsyncLocal{T}"/>s, so they do not cross into Temporal's worker threads). For tests.
    /// </summary>
    internal static IDisposable Register(ActionDescriptor descriptor, Func<ActionRun, Task<ActionResult>> handler)
    {
        var previous = Extra.Value;
        var registry = ActionRegistry.Use(ActionRegistry.Current.With(descriptor));
        Extra.Value = new Dictionary<string, Func<ActionRun, Task<ActionResult>>>(
            previous ?? new Dictionary<string, Func<ActionRun, Task<ActionResult>>>(), StringComparer.Ordinal)
        {
            [descriptor.Name] = handler,
        };
        return new Restore(() =>
        {
            Extra.Value = previous;
            registry.Dispose();
        });
    }

    sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    /// <summary>
    /// A <c>clean_up</c> route: resets the work branch in each repository to the revision the step
    /// started from, recorded when it last touched the repository, by an expected-revision push. What
    /// the reset removes is kept under <c>refs/feature-flow/superseded/...</c>, and the hidden references of the run's
    /// agent steps that build beyond that revision are moved back to it, so a re-run step does not pick up discarded
    /// commits. A step that never touched a repository resets nothing. A work error (a refused push) is
    /// returned, so the run asks a person; only infrastructure errors are thrown, to be retried. A dry run resets on its dry-run VCS.
    /// </summary>
    public async Task<CleanUpResult> CleanUpAsync(string runId, string stepId, int executions, IReadOnlyList<string> repositories, string workBranch,
        IReadOnlyList<string> stepIds, CancellationToken ct, bool dryRun = false)
    {
        var events = new List<string>();
        try
        {
            return new CleanUpResult(await ResetAsync(runId, stepId, executions, repositories, workBranch, stepIds, events, dryRun, ct), null);
        }
        catch (ActionStop stop)
        {
            // The resets made before the stop are still reported.
            return new CleanUpResult(events, stop.Message);
        }
    }

    async Task<IReadOnlyList<string>> ResetAsync(string runId, string stepId, int executions, IReadOnlyList<string> repositories, string workBranch,
        IReadOnlyList<string> stepIds, List<string> events, bool dryRun, CancellationToken ct)
    {
        if (providers.ForRun("vcs", dryRun) is not IVcsProvider vcs)
            return ["clean_up: no VCS provider is configured; nothing to reset"];
        var starts = new Dictionary<string, string>(StringComparer.Ordinal);
        // A restarted run's executions go on from the ended run's, whose events are under its id.
        var line = await LineAsync(runId, ct);
        for (var n = executions; n >= 1 && starts.Count == 0; n--)
            foreach (var id in line)
                foreach (var e in await EventsOfAsync($"{id}/{stepId}/{n}", ct))
                    if (e is { Kind: ActionRun.StartEvent, Data: { Repository: { } repo, Revision: { } revision } })
                        starts.TryAdd(repo, revision);
        if (starts.Count == 0)
            return [$"clean_up: {stepId} recorded no start revision in any repository; nothing to reset"];

        foreach (var name in repositories)
        {
            if (!starts.TryGetValue(name, out var start))
                continue;
            var repo = new RepoRef(name);
            var reference = "refs/heads/" + workBranch;
            var current = Must(await vcs.ResolveAsync(repo, reference, ct), "read the work branch");
            if (current is not null && current != start)
            {
                await KeepAsync(vcs, repo, WorkRefs.Superseded(runId, stepId, current), current, ct);
                Must(await vcs.PushAsync(repo, reference, start, null, current, ct), "reset the work branch");
                events.Add($"clean_up: reset {name} {workBranch} from {Revisions.Short(current)} to {Revisions.Short(start)}, where {stepId} started");
            }

            foreach (var step in stepIds)
            {
                var hidden = WorkRefs.Hidden(line[^1], step);
                if (Must(await vcs.ResolveAsync(repo, hidden, ct), "read a hidden reference") is not { } at || at == start
                    || Must(await vcs.DescendsFromAsync(repo, start, at, ct), "compare a hidden reference"))
                    continue;
                await KeepAsync(vcs, repo, WorkRefs.Superseded(runId, step, at), at, ct);
                Must(await vcs.PushAsync(repo, hidden, start, null, at, ct), "move a hidden reference back");
                events.Add($"clean_up: moved {name} {hidden} back from {Revisions.Short(at)} to {Revisions.Short(start)}");
            }
        }

        return events.Count == 0 ? [$"clean_up: {workBranch} is already where {stepId} started"] : events;
    }

    static async Task KeepAsync(IVcsProvider vcs, RepoRef repo, string reference, string revision, CancellationToken ct)
    {
        if (Must(await vcs.ResolveAsync(repo, reference, ct), "read a superseded reference") is null)
            Must(await vcs.PushAsync(repo, reference, revision, null, null, ct), "keep superseded commits");
    }

    /// <summary>The run, then the runs it goes on from (<see cref="RunRecord.RestartedFrom"/>), the first of the line last.</summary>
    internal async Task<IReadOnlyList<string>> LineAsync(string runId, CancellationToken ct)
    {
        var line = new List<string>();
        for (string? id = runId; id is not null;)
        {
            line.Add(id);
            id = Must(await providers.Required<IRecordStoreProvider>("record_store")
                    .QueryAsync<RunRecord>(Queries.Run, new Dictionary<string, string> { ["run_id"] = id }, ct),
                "read the run").FirstOrDefault()?.RestartedFrom;
        }

        return line;
    }

    internal async Task<IReadOnlyList<AgentEventRecord>> EventsOfAsync(string stepKey, CancellationToken ct) =>
        Must(await providers.Required<IRecordStoreProvider>("record_store").QueryAsync<AgentEventRecord>(Queries.AgentEvents,
            new Dictionary<string, string> { ["step_key"] = stepKey }, ct), "read the step's events");

    /// <summary>A provider result's value, or its error thrown as <see cref="ProviderError.ForStep"/> classifies it.</summary>
    internal static T Must<T>(ProviderResult<T> result, string what)
    {
        if (result.Ok)
            return result.Value!;
        var (kind, reason) = result.Error!.ForStep();
        throw kind is null ? new ActionInfrastructureException($"{what}: {reason}") : new ActionStop(kind, $"{what}: {reason}");
    }

    /// <summary>The name an action's own evidence has in the artifact index, apart from any artifact the step declares.</summary>
    public static string IndexName(string type) => "evidence:" + type;
}

/// <summary>What a <c>clean_up</c> reset did, and the work error that stopped it, if one did.</summary>
public sealed record CleanUpResult(IReadOnlyList<string> Events, string? Error);

/// <summary>How often actions poll, and their default limits. Tests shorten them.</summary>
public sealed record ActionOptions(TimeSpan PollInterval, TimeSpan CiPollInterval, TimeSpan CommandTimeout)
{
    public static readonly ActionOptions Default = new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(30));

    /// <summary>How long an external reviewer may stay pending before <c>findings.record</c> reports it <c>unavailable</c>.</summary>
    public TimeSpan ReviewTimeout { get; init; } = TimeSpan.FromMinutes(30);
}

/// <summary>Ends an action early: a work failure, or an intervention (cannot answer).</summary>
sealed class ActionStop(string kind, string message) : Exception(message)
{
    public string Kind { get; } = kind;

    public static ActionStop CannotAnswer(string message) => new(StepOutcome.CannotAnswer, message);

    public static ActionStop Failed(string message) => new(StepOutcome.WorkFailed, message);
}

/// <summary>One action call: its inputs and scope, the providers it uses, and what it records.</summary>
sealed class ActionRun(EngineActions owner, StepCall call, ActionScope scope, Action heartbeat, CancellationToken ct)
{
    /// <summary>The event recording the revision a step started from in a repository, which a <c>clean_up</c> route resets to.</summary>
    public const string StartEvent = "start";

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public StepCall Call => call;
    public ActionScope Scope => scope;
    public CancellationToken Ct => ct;
    public ActionOptions Options => owner.Options;

    internal ProviderSet Providers => owner.Providers;
    public List<string> Events { get; } = [];
    public IReadOnlyDictionary<string, object?> Inputs { get; set; } = new Dictionary<string, object?>();
    public string Key => call.Step.IdempotencyKey;

    public void Heartbeat() => heartbeat();

    // ---- Inputs ----

    public string? String(string name) => Inputs.GetValueOrDefault(name) as string;

    public bool Bool(string name, bool fallback) => Inputs.GetValueOrDefault(name) as bool? ?? fallback;

    public IReadOnlyList<string> Strings(string name) =>
        (Inputs.GetValueOrDefault(name) as IEnumerable<object?> ?? []).Select(x => Convert.ToString(x, CultureInfo.InvariantCulture) ?? "").ToList();

    public TimeSpan Duration(string name, TimeSpan fallback) => String(name) is { } text && Durations.Parse(text) is { } d ? d : fallback;

    // ---- Providers ----

    public T Provider<T>(string type) where T : class =>
        owner.Providers.ForRun(type, call.DryRun) as T
        ?? throw ActionStop.CannotAnswer($"{call.What} needs a {type} provider, and none that can serve it is configured");

    public T? Optional<T>(string type) where T : class => owner.Providers.ForRun(type, call.DryRun) as T;

    /// <summary>A provider instance by name, such as the findings source a step names.</summary>
    public T? Instance<T>(string type, string name) where T : class => owner.Providers.Instance(type, name) as T;

    /// <summary>
    /// The run whose id names the work outside the engine, its branches, pull requests and comments: the first of a restarted
    /// run's line, else the run.
    /// </summary>
    public string WorkRunId => call.Step.WorkRunId ?? call.Step.RunId;

    public IVcsProvider Vcs => Provider<IVcsProvider>("vcs");

    public ICodeHostProvider CodeHost => Provider<ICodeHostProvider>("code_host");

    IArtifactStoreProvider Store => owner.Providers.Required<IArtifactStoreProvider>("artifact_store");

    IRecordStoreProvider Records => owner.Providers.Required<IRecordStoreProvider>("record_store");

    public static T Must<T>(ProviderResult<T> result, string what) => EngineActions.Must(result, what);

    /// <summary>
    /// The run's records of a query by <c>run_id</c>, after those of the runs it was restarted from, whose people and
    /// decisions are its own too.
    /// </summary>
    public async Task<IReadOnlyList<T>> OfLineAsync<T>(string query, string what)
    {
        var all = new List<T>();
        foreach (var id in (await owner.LineAsync(call.Step.RunId, ct)).Reverse())
            all.AddRange(Must(await Records.QueryAsync<T>(query, new Dictionary<string, string> { ["run_id"] = id }, ct), what));
        return all;
    }

    // ---- The repository ----

    /// <summary>The repository the step names, else the run's first.</summary>
    public RepoRef Repository(string? name = null) =>
        new(name ?? String("repository") ?? scope.Repository ?? scope.Repositories.FirstOrDefault()
            ?? throw ActionStop.CannotAnswer($"{call.What} names no repository and the run has none"));

    public string WorkReference => "refs/heads/" + scope.WorkBranch;

    readonly Dictionary<string, string> parentBranches = new(StringComparer.Ordinal);

    /// <summary>
    /// A child run's parent branch, else the repository's default branch, read from the code host, never from a file an agent
    /// can edit.
    /// </summary>
    public async Task<string> ParentBranchAsync(RepoRef repo)
    {
        if (scope.ParentBranch is { } given)
            return given;
        if (!parentBranches.TryGetValue(repo.FullName, out var branch))
            parentBranches[repo.FullName] = branch = Must(await CodeHost.GetDefaultBranchAsync(repo, ct), "read the default branch");
        return branch;
    }

    /// <summary>
    /// The work branch's revision, creating the branch from the parent branch the first time a step touches the
    /// repository. Records the revision the step started from, for a later <c>clean_up</c>.
    /// </summary>
    public async Task<string> WorkHeadAsync(RepoRef repo)
    {
        var parent = "";
        var branch = Must(await Vcs.EnsureBranchAsync(repo, scope.WorkBranch, async () =>
        {
            parent = await ParentBranchAsync(repo);
            return Must(await Vcs.ResolveAsync(repo, "refs/heads/" + parent, ct), "read the parent branch")
                   ?? throw ActionStop.CannotAnswer($"{repo.FullName} has no branch {parent} to start the work branch from");
        }, ct), "create the work branch");
        if (branch.Created)
            Events.Add($"created branch {scope.WorkBranch} in {repo.FullName} at {Revisions.Short(branch.Head)} from {parent}");
        await StartedAtAsync(repo, branch.Head);
        return branch.Head;
    }

    /// <summary>Records the revision the step started from in a repository.</summary>
    public Task StartedAtAsync(RepoRef repo, string revision) =>
        EventAsync(StartEvent, $"{repo.FullName} {revision}", new() { Repository = repo.FullName, Revision = revision });

    /// <summary>
    /// The repository manifest at a revision, read through the code host and recorded by hash. Null when the
    /// repository has none; a manifest that does not read stops the step for a person.
    /// </summary>
    public async Task<RepositoryManifest?> ManifestAsync(RepoRef repo, string revision)
    {
        if (Must(await CodeHost.ReadManifestAsync(repo, revision, ct), "read the repository manifest") is not { } manifest)
            return null;
        await EventAsync("manifest", $"{repo.FullName} {manifest.Hash} at {revision}");
        Events.Add($"manifest of {repo.FullName} at {Revisions.Short(revision)}: {manifest.Hash}");
        return manifest;
    }

    /// <summary>The pull request a <c>scm.pull_request</c> step of this run opened in the repository, if any.</summary>
    public PullRequestRef? PullRequest(RepoRef repo) =>
        scope.PullRequests.Select(ParsePullRequest).LastOrDefault(p => p is not null && p.Repo.FullName == repo.FullName);

    public static PullRequestRef? ParsePullRequest(string? text) =>
        text?.LastIndexOf('#') is { } at && at > 0 && int.TryParse(text[(at + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? new PullRequestRef(new RepoRef(text[..at]), n)
            : null;

    public static string Format(PullRequestRef pr) => $"{pr.Repo.FullName}#{pr.Number.ToString(CultureInfo.InvariantCulture)}";

    // ---- Records, evidence and reports ----

    public async Task EventAsync(string kind, string detail, AgentEventData? data = null) =>
        Must(await Records.AppendAsync(new RecordBatch(AgentEvents: [new AgentEventRecord(Key, kind, detail, DateTimeOffset.UtcNow, data)]), ct),
            "record an event");

    public Task<IReadOnlyList<AgentEventRecord>> EventsAsync() => owner.EventsOfAsync(Key, ct);

    /// <summary>
    /// Whether this execution of the step or an earlier one, those of the runs it was restarted from included, recorded
    /// <paramref name="kind"/> of <paramref name="revision"/>.
    /// </summary>
    public async Task<bool> RecordedAsync(string kind, string revision)
    {
        foreach (var id in await owner.LineAsync(call.Step.RunId, ct))
            for (var n = call.Step.Execution; n >= 1; n--)
                if ((await owner.EventsOfAsync($"{id}/{call.Step.StepId}/{n}", ct)).Any(e => e.Kind == kind && e.Data?.Revision == revision))
                    return true;
        return false;
    }

    /// <summary>
    /// What this execution of the step first recorded as <paramref name="kind"/>, making and recording it now if it never did:
    /// what a polling action keeps across its retries (the head it waits on, a review it asked for).
    /// </summary>
    public async Task<AgentEventData> RememberAsync(string kind, Func<Task<(string Detail, AgentEventData Data)>> make) =>
        (await RememberEventAsync(kind, make)).Data!;

    /// <summary>
    /// As above, giving the whole record, so its time is known too (when a CI run was triggered). A record from before
    /// its data was kept counts as none, so a step then in progress makes it again.
    /// </summary>
    public async Task<AgentEventRecord> RememberEventAsync(string kind, Func<Task<(string Detail, AgentEventData Data)>> make)
    {
        if ((await EventsAsync()).FirstOrDefault(e => e.Kind == kind && e.Data is not null) is { } recorded)
            return recorded;
        var (detail, data) = await make();
        var record = new AgentEventRecord(Key, kind, detail, DateTimeOffset.UtcNow, data);
        Must(await Records.AppendAsync(new RecordBatch(AgentEvents: [record]), ct), "record an event");
        return record;
    }

    /// <summary>When this execution of the step began waiting, kept across the activity's retries.</summary>
    public async Task<DateTimeOffset> SinceAsync() =>
        (await RememberEventAsync("since", () => Task.FromResult(("began waiting", new AgentEventData())))).At;

    public async Task<string> PutJsonAsync(object value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        return Must(await Store.PutAsync(new MemoryStream(bytes), ct), "store evidence").Id;
    }

    public async Task<string> ReadTextAsync(string reference)
    {
        await using var stream = Must(await Store.GetAsync(new ArtifactRef(reference), ct), $"read artifact {reference}");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync(ct);
    }

    /// <summary>
    /// The last <paramref name="maxLines"/> lines of a text artifact, each cut to <paramref name="maxLength"/>, and how many
    /// came before them.
    /// </summary>
    public async Task<(int Omitted, IReadOnlyList<string> Lines)> ReadTailAsync(string reference, int maxLines, int maxLength)
    {
        await using var stream = Must(await Store.GetAsync(new ArtifactRef(reference), ct), $"read artifact {reference}");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var (omitted, lines) = (0, new Queue<string>());
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            lines.Enqueue(line.Length > maxLength ? line[..maxLength] : line);
            if (lines.Count <= maxLines)
                continue;
            lines.Dequeue();
            omitted++;
        }

        return (omitted, lines.ToList());
    }

    /// <summary>
    /// The run's evidence of a type (by its name, such as <c>test_results</c>), read as <typeparamref name="T"/>: only
    /// artifacts of a type marked <c>evidence: true</c> that one of <paramref name="producers"/> made. An agent's
    /// artifact, or one of an ordinary type with the same name, is never evidence. Unreadable
    /// ones are skipped.
    /// </summary>
    public async Task<List<(ArtifactEntry Entry, T Value)>> EvidenceAsync<T>(string type, params string[] producers)
    {
        var list = new List<(ArtifactEntry, T)>();
        foreach (var entry in scope.Artifacts.Where(a => a.Evidence && a.Action is { } action && producers.Contains(action) && TypeName(a.Type) == type))
        {
            try
            {
                if (JsonSerializer.Deserialize<T>(await ReadTextAsync(entry.Ref), Json) is { } value)
                    list.Add((entry, value));
            }
            catch (JsonException)
            {
                Events.Add($"{entry.StepId}'s {entry.Name} is not {type} evidence; ignored");
            }
        }

        return list;
    }

    static string? TypeName(string? type) => type is null ? null : LibraryReference.TryParse(type)?.Name ?? type;

    string? reportedEvidence;

    /// <summary>
    /// Marks the action's evidence for the artifact index when the step declares no artifact for the outcome (an action that
    /// builds its own report calls this). It is indexed as the action's evidence type (<see cref="ActionDescriptor.Evidence"/>)
    /// under <see cref="EngineActions.IndexName"/>, so a check that reads evidence, such as <c>delivery.report</c> reading
    /// reverts, does not depend on how the template was written, and no evidence is indexed twice.
    /// </summary>
    public void IndexIfUndeclared(string outcome, string? evidence) =>
        reportedEvidence = evidence is not null && !call.Contract.ArtifactsFor(outcome).Any() ? evidence : null;

    /// <summary>Writes evidence the report carried but the step does not declare into the artifact index; once per execution.</summary>
    public async Task IndexEvidenceAsync()
    {
        // A session's pre-submit check is not a step's execution: its evidence is not the run's.
        if (reportedEvidence is not { } reference || Model.Actions.Get(call.What)?.Evidence is not { } type
            || SessionNames.IsCheckKey(call.Step.IdempotencyKey))
            return;
        var record = new ArtifactRecord(call.Step.RunId, call.Step.StepId, call.Step.Execution, EngineActions.IndexName(type), type, reference, call.What,
            true, DateTimeOffset.UtcNow);
        Must(await Records.AppendAsync(new RecordBatch(Artifacts: [record]), ct), "index the evidence");
    }

    /// <summary>This run's evidence of a type that <paramref name="action"/> made, from the artifact index, read as <typeparamref name="T"/>.</summary>
    public async Task<List<T>> IndexedEvidenceAsync<T>(string type, string action)
    {
        var records = Must(await Records.QueryAsync<ArtifactRecord>(Queries.Artifacts, new Dictionary<string, string> { ["run_id"] = call.Step.RunId }, ct),
            "read the artifact index");
        var list = new List<T>();
        foreach (var reference in records
                     .Where(r => r.RunId == call.Step.RunId && r.Evidence && r.Action == action && r.Name == EngineActions.IndexName(type))
                     .Select(r => r.Ref).Distinct())
            try
            {
                if (JsonSerializer.Deserialize<T>(await ReadTextAsync(reference), Json) is { } value)
                    list.Add(value);
            }
            catch (JsonException)
            {
                Events.Add($"indexed {type} {reference} does not read; ignored");
            }

        return list;
    }

    /// <summary>
    /// A report with an outcome, outputs (plain values), the evidence as every artifact the outcome promises, and why there was
    /// nothing to do (<see cref="StepReport.NothingToDo"/>), if there was not.
    /// </summary>
    public ActionResult Report(string outcome, IReadOnlyDictionary<string, object?>? outputs = null, string? evidence = null, string? nothingToDo = null)
    {
        IndexIfUndeclared(outcome, evidence);
        var artifacts = new Dictionary<string, string>(StringComparer.Ordinal);
        if (evidence is not null)
            foreach (var name in call.Contract.ArtifactsFor(outcome))
                artifacts[name] = evidence;
        if (evidence is not null && artifacts.Count == 0)
            Events.Add($"evidence {evidence} is not kept as an artifact: the step declares none for {outcome}");
        var values = new Dictionary<string, string>(call.Contract.ZeroOutputs, StringComparer.Ordinal);
        foreach (var (key, value) in outputs ?? new Dictionary<string, object?>())
            values[key] = YamlWriter.WritePlain(value);
        return ActionResult.Reported(new StepReport(outcome, values, artifacts, SummaryOf(outcome)) { NothingToDo = nothingToDo }, Events);
    }

    /// <summary>
    /// A report's summary: <c>&lt;step&gt;: &lt;outcome&gt;</c>, and for an outcome that is not a success, what the action
    /// found (its events) after it, so the agent step it routes back to is told why.
    /// </summary>
    public string SummaryOf(string outcome)
    {
        var summary = $"{call.Step.StepId}: {outcome}";
        return Events.Count == 0 || call.Contract.Outcomes.Any(o => o.Name == outcome && o.Class == "success")
            ? summary
            : $"{summary}: {string.Join("; ", Events)}";
    }

    public static JsonSerializerOptions JsonOptions => Json;
}
