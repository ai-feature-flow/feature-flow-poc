using System.Text;
using System.Text.Json;
using FeatureFlow.Engine.Actions;
using FeatureFlow.Interpreter;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Model.Yaml;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Validation;
using Temporalio.Activities;
using Temporalio.Client;
using Temporalio.Exceptions;

namespace FeatureFlow.Engine;

/// <summary>A library's content files, as workflow code receives them from the lock.</summary>
public sealed record LibrarySnapshot(string Name, IReadOnlyDictionary<string, string> Files);

/// <summary>
/// What run start gives the workflow: the locked libraries, the run's policy, any blocking diagnostics, and the effective
/// policy view (docs/05 section 7) for the run start record. <see cref="Ended"/> is the state a restart begins from.
/// </summary>
public sealed record Prepared(IReadOnlyList<LibrarySnapshot> Libraries, RunPolicy Policy, IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings,
    IReadOnlyDictionary<string, string>? DefaultBranches = null, IReadOnlyList<string>? EffectivePolicy = null, CarriedCore? Ended = null);

/// <summary>A child run as its parent reads it: its Temporal status, its result (its run status), and the latest artifact of each name it produced.</summary>
public sealed record ChildRead(string Status, string? Result, IReadOnlyDictionary<string, string>? Artifacts = null);

/// <summary>A <c>clean_up</c> reset: the step it resets for and how often it has run, the run's repositories and work branch, and every step that has run (their hidden references).</summary>
public sealed record CleanUpCall(string RunId, string StepId, int Executions, IReadOnlyList<string> Repositories, string WorkBranch, IReadOnlyList<string> StepIds,
    bool DryRun);

/// <summary>
/// The engine's activities (docs/02 section 2.2). Provider errors are classified here (docs/06 section 1.1):
/// an infrastructure error is thrown, so Temporal retries it and no attempt is used; a work error is returned
/// for the core to count.
/// </summary>
public sealed partial class RunActivities(EngineServices services, ITemporalClient? client)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    readonly EngineActions actions = new(services.Providers);

    /// <summary>
    /// Run start (docs/07 section 7): load the locked libraries, then checks 18, 19, 21 and 22 against this worker's configuration.
    /// A restart is checked as it will begin, from the ended run's state, and once it passes takes over what the ended run left.
    /// </summary>
    [Activity]
    public async Task<Prepared> PrepareAsync(RunStart start)
    {
        var ct = ActivityExecutionContext.Current.CancellationToken;
        var snapshots = await LoadLibrariesAsync(start.LockRef);
        var d = new DiagnosticBag();
        IReadOnlyDictionary<string, string>? defaultBranches = null;
        IReadOnlyList<string>? effective = null;
        var libraries = Build(snapshots, d);
        var declared = libraries.All.SelectMany(l => l.DecisionTypes).ToList();
        var policy = start.Policy ?? services.Policy(declared) with { RequireReview = RequiresReview(services.Organisation.Policy, start.Template) };
        // A child's approval follows its own repositories' team, like the API's for its waits; it may have one team at most
        // (LOG 217), as the API checks for a run it starts.
        var oneTeam = Approval.MoreThanOneTeam(services.Organisation, start.Repositories);
        var team = Approval.TeamFor(services.Organisation, start.Repositories);
        EffectiveApproval ApprovalOf(string type) => Approval.For(type, services.Organisation.Policy, team, declared);
        var ended = start.Restart is { } restart ? RunCore.ReadState(await ReadTextAsync(restart.StateRef)) : null;
        string? cannotRestart = null;
        var template = LibraryReference.TryParse(start.Template);
        if (template is null)
            d.Add(Checks.ReferenceResolves, $"'{start.Template}' is not a template reference");
        else
        {
            RunCore? core;
            if (ended is not null)
                (core, cannotRestart) = RunCore.Restart(libraries, template, ended, start.RunId, start.Restart!, policy.ToOptions());
            else
            {
                (core, var loaded) = RunCore.Start(libraries, template, RunInfoOf(start), policy.ToOptions());
                d.AddRange(loaded);
            }

            RunStartChecks.LibraryRequirements(libraries, EngineInfo.Version, d);
            if (core is not null)
            {
                // Each need is asked of the instance that serves it: an agent step's runtime is the one its role maps to, as the agent
                // worker picks it (AgentActivities, NameForRun); a dry run's is its dry_run instance, whatever the mapping.
                RunStartChecks.Providers(core.Plan, libraries, (type, chosen) => services.Providers.ForRun(type, chosen, start.DryRun) is not null,
                    role => !start.DryRun && policy.AgentEntryFor(role) is { } entry ? (entry.Mapping.AgentRuntime, entry.Key) : null, d);
                RunStartChecks.TrackerStatusMap(core.Plan, services.Providers.NameForRun("tracker", null, start.DryRun),
                    (services.Providers.ForRun("tracker", start.DryRun) as ITrackerProvider)?.MappedStatuses, d);
                RunStartChecks.Caps(core.Plan, services.Organisation.Policy, core.Allowance, d, root: start.ParentWorkflowId is null, approval: ApprovalOf);
                if (services.Providers.ForRun("code_host", start.DryRun) is ICodeHostProvider host)
                    defaultBranches = await RepositoryChecksAsync(host, core, start, policy, services.Organisation.Policy.RequireProtection, d, ct);
                effective = EffectivePolicy.Lines(EffectivePolicy.For(core.Plan, services.Organisation.Policy, ApprovalOf, step => MergeTargets(core, start, step, defaultBranches)));
            }
        }

        foreach (var type in new[] { "artifact_store", "record_store" })
            if (services.Providers.ForRun(type, start.DryRun) is { } provider && await provider.CheckAsync(ct) is { Ok: false } failed)
                throw new ApplicationFailureException($"{type} is not usable: {failed.Error!.Message}");

        var errors = d.Where(x => x.Blocks).Select(x => x.ToString()).Concat(new[] { oneTeam, cannotRestart }.OfType<string>()).ToList();
        if (start.Restart is { } from && errors.Count == 0)
            await TakeOverAsync(from.RunId, start.RunId, ct);
        return new Prepared(snapshots, policy, errors, d.Where(x => !x.Blocks).Select(x => x.ToString()).ToList(), defaultBranches, effective, ended);
    }

    /// <summary>
    /// A merge step's resolved <c>engine_can_merge</c> and targets for the effective policy view, as check 23 resolves them:
    /// the step's repository or every repository of the run, each with its default branch where the merge goes into it.
    /// </summary>
    static (bool? EngineCanMerge, IReadOnlyList<MergeTarget> Targets) MergeTargets(RunCore core, RunStart start, Model.Plans.Step step,
        IReadOnlyDictionary<string, string>? defaults)
    {
        bool? engineCanMerge;
        IReadOnlyList<string> repositories;
        try
        {
            repositories = core.ResolveRepository(step.Id) is { } one ? [one] : start.Repositories;
        }
        catch (EvaluationException)
        {
            repositories = start.Repositories;
        }

        try
        {
            engineCanMerge = core.ResolveInputs(step.Id).GetValueOrDefault("engine_can_merge", true) as bool?;
        }
        catch (EvaluationException)
        {
            engineCanMerge = null;
        }

        return (engineCanMerge, repositories.Select(r => new MergeTarget(r,
            defaults?.GetValueOrDefault(r) is { } branch && (start.ParentBranch ?? branch) == branch ? branch : null)).ToList());
    }

    /// <summary>
    /// The run-start checks that read the code host (docs/09 section 2), for each repository of the run: 24, its default
    /// branch is protected, or the person who started the run accepted that it is not; and 23, F1, for a run whose parent
    /// branch is the default branch: a merge step asking for an engine merge needs the organisation's leave for that
    /// repository. The default branch is read from the code host, never the plan.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, string>> RepositoryChecksAsync(ICodeHostProvider host, RunCore core, RunStart start, RunPolicy policy,
        bool requireProtection, DiagnosticBag d, CancellationToken ct)
    {
        var defaults = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in start.Repositories)
        {
            var repo = new RepoRef(name);
            var branch = await host.GetDefaultBranchAsync(repo, ct);
            if (Readable(branch, $"{name}: the default branch", Checks.BranchProtection, d) is not { } defaultBranch)
                continue;
            defaults[name] = defaultBranch;
            // Check 36: the engine writes to its work branch freely; one that is the default or parent branch would put
            // those writes, and a clean_up's reset, straight onto it (review 11).
            var work = core.WorkBranch();
            if (work == defaultBranch || work == start.ParentBranch)
                d.Add(Checks.WorkBranch, $"{name}: the run's work branch '{work}' is its {(work == defaultBranch ? "default" : "parent")} branch; the engine writes only to a branch of its own (metadata.branch_pattern)");
            if (Readable(await host.GetBranchProtectionAsync(repo, defaultBranch, ct), $"{name}: the protection of {defaultBranch}", Checks.BranchProtection, d) is { } protection)
                RunStartChecks.BranchProtection(name, defaultBranch, protection.Protected, requireProtection,
                    start.AcceptedUnprotected?.Contains(name) == true ? start.Requester : null, d);
        }

        // F1 governs the step that merges (the action that counts races, LOG 61): who may merge into the default branch.
        foreach (var step in core.Plan.AllSteps.Where(s => s.Descriptor is { CountsRaces: true }))
        {
            IReadOnlyList<string> targets;
            bool? engineCanMerge;
            try
            {
                targets = core.ResolveRepository(step.Id) is { } one ? [one] : start.Repositories;
            }
            catch (EvaluationException)
            {
                targets = start.Repositories;
            }

            try
            {
                engineCanMerge = core.ResolveInputs(step.Id).GetValueOrDefault("engine_can_merge", true) as bool?;
            }
            catch (EvaluationException)
            {
                engineCanMerge = null;
            }

            // F1 governs merges into the default branch only: a run whose parent branch is another (a child's, or one its
            // start names, LOG 137) merges there.
            foreach (var name in targets.Where(n => defaults.TryGetValue(n, out var branch) && (start.ParentBranch ?? branch) == branch))
                RunStartChecks.EngineMerge(step.Id, name, defaults[name], engineCanMerge, policy.EngineMayMerge ?? [], step.Location, d);
        }

        return defaults;
    }

    /// <summary>
    /// A code host read's value. A configuration fault (docs/06 section 1.1), like any work error, is a blocking
    /// diagnostic of the check that needed it, so the start is refused; any other infrastructure error is retried.
    /// </summary>
    static T? Readable<T>(ProviderResult<T> result, string what, int check, DiagnosticBag d)
    {
        if (result.Ok)
            return result.Value;
        if (result.Error!.IsConfigurationFault)
        {
            d.Add(check, $"{what} cannot be read: {result.Error.DescribeFault()}");
            return default;
        }

        if (result.Error!.Class == ProviderErrorClass.Infrastructure)
            throw new ApplicationFailureException($"{what}: {result.Error.Reason}: {result.Error.Message}", errorType: "infrastructure");
        d.Add(check, $"{what} cannot be read: {result.Error.Reason}: {result.Error.Message}");
        return default;
    }

    /// <summary>The lock's libraries, each file resolved by its content hash from the artifact store (docs/08 section 3).</summary>
    [Activity]
    public async Task<IReadOnlyList<LibrarySnapshot>> LoadLibrariesAsync(string lockRef)
    {
        var lockText = await ReadTextAsync(lockRef);
        var lockDocument = JsonSerializer.Deserialize<LibraryLock>(lockText, Json) ?? throw new ApplicationFailureException("the lock does not read");
        var list = new List<LibrarySnapshot>();
        foreach (var library in lockDocument.Libraries)
        {
            var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var (path, hash) in library.Files)
                files[path] = await ReadTextAsync(hash);
            list.Add(new LibrarySnapshot(library.Name, files));
        }

        return list;
    }

    async Task<string> ReadTextAsync(string reference)
    {
        var ct = ActivityExecutionContext.HasCurrent ? ActivityExecutionContext.Current.CancellationToken : CancellationToken.None;
        var got = await services.ArtifactStore.GetAsync(new ArtifactRef(reference), ct);
        if (!got.Ok)
            throw new ApplicationFailureException($"artifact {reference}: {got.Error!.Message}", nonRetryable: got.Error.Class == ProviderErrorClass.Work);
        await using var stream = got.Value!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync(ct);
    }

    public static LibrarySet Build(IEnumerable<LibrarySnapshot> snapshots, DiagnosticBag d) =>
        new(snapshots.Select(s => Library.Library.FromFiles(new LibraryFiles(s.Files), d)).OfType<Library.Library>());

    public static RunInfo RunInfoOf(RunStart start) =>
        new(start.RunId, start.Repositories,
            start.Parameters.ToDictionary(kv => kv.Key, kv => YamlWriter.Read(kv.Value, $"params.{kv.Key}")),
            start.ParentWorkflowId, start.TrackerIssue, start.ParentBranch, ParentArtifacts: start.ParentArtifacts, RootArtifacts: start.RootArtifacts,
            ParentContext: start.ParentContext);

    // The agent step's activity, RunAgentStep, is the agent worker's: Engine.Agent's AgentActivities (M4).

    /// <summary>
    /// An engine action, run by its handler against the providers the run uses: a dry run's are its <c>dry_run</c>
    /// instances (docs/07 section 5). An action with no handler, or whose provider is not configured, cannot answer, so
    /// the run raises an intervention rather than Temporal retrying it for ever (LOG 352). An action
    /// still waiting fails retryably with its poll interval as the next delay, so it holds no worker slot between reads.
    /// </summary>
    [Activity]
    public async Task<StepOutcome> RunActionAsync(StepCall call, ActionScope scope)
    {
        var context = ActivityExecutionContext.Current;
        ActionResult result;
        try
        {
            result = await actions.RunAsync(call, scope, () => context.Heartbeat(), context.CancellationToken);
        }
        catch (ActionInfrastructureException e)
        {
            throw new ApplicationFailureException(e.Message, errorType: "infrastructure");
        }

        if (result.Kind == ActionResult.Wait)
            throw new ApplicationFailureException($"waiting: {result.Reason}", errorType: "waiting", nextRetryDelay: result.Delay);
        return result.ToOutcome() with { Inputs = CheckInputs.Digest(call, scope) };
    }

    /// <summary>A <c>clean_up</c> route's branch reset before its target step runs again (docs/03 section 4.1; M3 follow-up 5).</summary>
    [Activity]
    public async Task<CleanUpResult> CleanUpAsync(CleanUpCall call)
    {
        try
        {
            return await actions.CleanUpAsync(call.RunId, call.StepId, call.Executions, call.Repositories, call.WorkBranch, call.StepIds,
                ActivityExecutionContext.Current.CancellationToken, call.DryRun);
        }
        catch (ActionInfrastructureException e)
        {
            // Only infrastructure is retried; a work error comes back in the result and the run asks a person.
            throw new ApplicationFailureException(e.Message, errorType: "infrastructure");
        }
    }

    /// <summary><c>plan.expand</c>'s read (docs/04 section 6.2): the list artifact's items, as JSON text, at most 500.</summary>
    [Activity]
    public async Task<string> ReadListAsync(string artifactRef)
    {
        var text = await ReadTextAsync(artifactRef);
        var d = new DiagnosticBag();
        var node = YamlText.Parse(text, artifactRef, d);
        var items = node switch
        {
            YSeq seq => seq,
            YMap map when map["items"] is YSeq seq => seq,
            _ => throw new ApplicationFailureException($"{artifactRef} holds no list of items", nonRetryable: true),
        };
        return YamlWriter.Write(items);
    }

    /// <summary>The parent's confirm read of a child (docs/02 section 3): its status as Temporal holds it. The signal was a hint.</summary>
    [Activity]
    public async Task<ChildRead> ReadChildAsync(string workflowId)
    {
        var ct = ActivityExecutionContext.Current.CancellationToken;
        var handle = (client ?? throw new InvalidOperationException("no Temporal client")).GetWorkflowHandle(workflowId);
        string? result = null;
        try
        {
            // The child signals just before it returns, so it may still be running for a moment.
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromSeconds(60));
            result = await handle.GetResultAsync<string>(rpcOptions: new RpcOptions { CancellationToken = wait.Token });
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Not completed normally; the description says how it ended.
        }

        var description = await handle.DescribeAsync(new() { Rpc = new RpcOptions { CancellationToken = ct } });
        // The child's own artifacts from the artifact index (its run id is its workflow id): the latest of each name. Its
        // transcripts, prompts and plan revisions are indexed for people to read, not for a parent to consume (LOG 393).
        var indexed = await services.RecordStore.QueryAsync<ArtifactRecord>(Queries.Artifacts, new Dictionary<string, string> { ["run_id"] = workflowId }, ct);
        if (!indexed.Ok)
            throw new ApplicationFailureException($"the artifact index cannot be read: {indexed.Error!.Message}", errorType: "infrastructure");
        return new ChildRead(description.Status.ToString(), result, ChildArtifacts(workflowId, indexed.Value!));
    }

    /// <summary>The artifacts a parent may consume of a child: the latest of each name in the child's own index, less what is indexed for people only.</summary>
    internal static SortedDictionary<string, string> ChildArtifacts(string childId, IEnumerable<ArtifactRecord> indexed)
    {
        var artifacts = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var record in indexed.Where(r => r.RunId == childId && !ArtifactNames.ForPeopleOnly(r)))
            artifacts[record.Name] = record.Ref;
        return artifacts;
    }

    /// <summary>
    /// Watches child runs a parent carried over a hand-over, which it can no longer await as children (M3 follow-up 10):
    /// returns, with the ids of those that have closed, as soon as one has, however it ended. A child that ends without
    /// signalling (terminated, or failed before it could) is noticed this way. It holds no state, so the parent cancels it
    /// at its next hand-over and the next run starts it again.
    /// </summary>
    [Activity]
    public async Task<IReadOnlyList<string>> WatchChildrenAsync(IReadOnlyList<string> workflowIds)
    {
        var context = ActivityExecutionContext.Current;
        var ct = context.CancellationToken;
        var temporal = client ?? throw new InvalidOperationException("no Temporal client");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task<string> ClosedAsync(string id)
        {
            var handle = temporal.GetWorkflowHandle(id);
            while (true)
            {
                try
                {
                    await handle.GetResultAsync<string>(rpcOptions: new RpcOptions { CancellationToken = stop.Token });
                    return id;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // Failed, terminated or cancelled ends the wait as a failure; a read error does not, so describe it.
                    var description = await handle.DescribeAsync(new() { Rpc = new RpcOptions { CancellationToken = stop.Token } });
                    if (description.Status != Temporalio.Api.Enums.V1.WorkflowExecutionStatus.Running)
                        return id;
                    await Task.Delay(TimeSpan.FromSeconds(5), stop.Token);
                }
            }
        }

        var watches = workflowIds.Select(ClosedAsync).ToList();
        var any = Task.WhenAny(watches);
        while (!any.IsCompleted)
        {
            context.Heartbeat();
            await Task.WhenAny(any, Task.Delay(TimeSpan.FromSeconds(10), ct));
            ct.ThrowIfCancellationRequested();
        }

        // A watch that failed to read is retried by Temporal, not taken for an end.
        await await any;
        await stop.CancelAsync();
        return watches.Where(w => w.IsCompletedSuccessfully).Select(w => w.Result).ToList();
    }

    /// <summary>
    /// Writes records for the API to read (docs/02 section 5), and indexes each plan revision given: stored as JSON in the
    /// artifact store and recorded under no step, its revision as the execution (LOG 404). <paramref name="ended"/>, a root
    /// run's state when it ends, is indexed the same way with the record that ends it, for a restart;
    /// it has a default so that a call scheduled without it still runs.
    /// </summary>
    [Activity]
    public async Task RecordAsync(RecordBatch batch, IReadOnlyList<PlanSource>? revisions, CarriedCore? ended = null)
    {
        var ct = ActivityExecutionContext.Current.CancellationToken;
        var indexed = new List<ArtifactRecord>(batch.Artifacts ?? []);
        async Task IndexAsync(string runId, int execution, string name, string text)
        {
            var stored = await services.ArtifactStore.PutAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), ct);
            if (!stored.Ok)
                throw new ApplicationFailureException($"artifact store: {stored.Error!.Message}");
            indexed.Add(new ArtifactRecord(runId, "", execution, name, name, stored.Value!.Id, null, false, DateTimeOffset.UtcNow));
        }

        foreach (var revision in revisions ?? [])
            await IndexAsync(revision.RunId, revision.Revision, ArtifactNames.PlanRevision, revision.Write());
        if (ended is not null)
            await IndexAsync(ended.Run.Id, 0, ArtifactNames.RunState, RunCore.WriteState(ended));
        if (indexed.Count > 0)
            batch = batch with { Artifacts = indexed };

        if (batch.Runs is { Count: > 0 } runs && runs.Any(r => r.TrackerIssue is not null))
            batch = batch with { Runs = await Task.WhenAll(runs.Select(r => WithTrackerTitleAsync(r, ct))) };

        var result = await services.RecordStore.AppendAsync(batch, ct);
        if (!result.Ok)
            throw new ApplicationFailureException($"record store: {result.Error!.Message}");
        // Notifications follow what was recorded; they are sent beside the run, which never waits for the chat.
        await new RunNotifier(services).StartAsync(client, batch, ct);
    }

    /// <summary>Sends one notification, for <see cref="NotifyWorkflow"/>.</summary>
    [Activity]
    public Task NotifyAsync(Notice notice) =>
        new RunNotifier(services).SendAsync(notice, ActivityExecutionContext.Current.CancellationToken);

    /// <summary>How long a run record waits for its tracker issue's title.</summary>
    internal static readonly TimeSpan TrackerTitleTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A run record with its tracker issue's title and link (A1): the stored record's while its issue is the same, else one
    /// read of the tracker, at most <see cref="TrackerTitleTimeout"/>. A read that fails, or no tracker, leaves them unset and
    /// never fails the record.
    /// </summary>
    async Task<RunRecord> WithTrackerTitleAsync(RunRecord run, CancellationToken ct)
    {
        if (run.TrackerIssue is not { } key || run.TrackerTitle is not null)
            return run;
        try
        {
            var stored = await services.RecordStore.QueryAsync<RunRecord>(Queries.Run, new Dictionary<string, string> { ["run_id"] = run.RunId }, ct);
            if (stored.Ok && stored.Value!.FirstOrDefault() is { TrackerTitle: { } title } kept && kept.TrackerIssue == key)
                return run with { TrackerTitle = title, TrackerUrl = kept.TrackerUrl };
            if (services.Providers.ForRun("tracker", run.DryRun) is not ITrackerProvider tracker)
                return run;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TrackerTitleTimeout);
            var read = await tracker.GetIssueAsync(new IssueRef(key), timeout.Token).WaitAsync(timeout.Token);
            return read.Ok ? run with { TrackerTitle = read.Value!.Title, TrackerUrl = read.Value.Url } : run;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return run;
        }
    }
}
