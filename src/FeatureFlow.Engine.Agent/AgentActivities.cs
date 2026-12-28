using System.Text;
using System.Text.Json;
using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;
using Microsoft.Extensions.Logging;
using Temporalio.Activities;
using Temporalio.Exceptions;

namespace FeatureFlow.Engine.Agent;

/// <summary>
/// The agent worker's settings: the URLs at which sandboxes reach its replicas (any replica serves any step,
/// RW17), the model proxy's base URL as sandboxes see it, how often commits are detected, the sandbox client
/// executable copied into each sandbox (LOG 67), how often a session's progress is read, and how often the activity
/// read is recorded (<see cref="AgentActivities.DefaultActivityFlush"/>).
/// </summary>
public sealed record AgentWorkerOptions(
    IReadOnlyList<string> AgentUrls,
    string ModelBaseUrl,
    TimeSpan CommitInterval,
    string? SandboxClient,
    TimeSpan? PollInterval = null,
    TimeSpan? ActivityFlush = null);

/// <summary>A work failure of the step: the attempt fails and the core counts it (docs/01 section 4).</summary>
public sealed class StepWorkException(string message) : Exception(message);

/// <summary>The step cannot produce a trustworthy outcome; the run raises an intervention (docs/04 section 1).</summary>
public sealed class StepCannotAnswerException(string message) : Exception(message);

/// <summary>
/// The agent step's activity (docs/04 section 3.1) on an agent worker. It is called by name, <c>RunAgentStep</c>,
/// because <c>Engine</c> may not reference this project (docs/11 section 2.3).
/// <para>
/// Prepare: create the sandbox, or re-attach to it by the step's key; check out the work branch from the hidden
/// reference if an earlier attempt pushed there, else from the branch; create the output folder (DR17), the home
/// directory (DR19) and the inputs manifest. Start the runtime with the step's token, or re-attach to its
/// session. Supervise: heartbeat, and push new commits to the hidden reference about every
/// <see cref="AgentWorkerOptions.CommitInterval"/>. Collect: the report the engine tools recorded, else the file
/// fallback, checked against the contract with correction turns. Finish: commit leftovers, push, move the work
/// branch once, copy the artifacts out, dispose of the sandbox.
/// </para>
/// <para>
/// Everything a later attempt needs is in the record store, the remote, or the sandbox, never in this worker's
/// memory, so a worker killed mid-step loses nothing: Temporal retries the activity and the next worker resumes
/// from the same sandbox (docs/02 section 4.3).
/// </para>
/// </summary>
public sealed partial class AgentActivities(ProviderSet providers, StepTokens tokens, AgentWorkerOptions options)
{
    readonly StepTokens tokens = tokens;
    readonly AgentWorkerOptions options = options;
    public const string ActivityName = "RunAgentStep";

    /// <summary>How often a running session's activity is recorded, at most: at most one <c>step_changed</c> per running step per flush.</summary>
    public static readonly TimeSpan DefaultActivityFlush = TimeSpan.FromSeconds(2);

    /// <summary>The most activity entries recorded for a session; past it, one <c>truncated</c> entry, and the transcript holds the rest.</summary>
    public const int ActivityCap = 500;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    readonly SemaphoreSlim clientGate = new(1, 1);
    ArtifactRef? clientArtifact;

    ProviderSet Providers => providers;

    IRecordStoreProvider Records => providers.Required<IRecordStoreProvider>("record_store");

    IArtifactStoreProvider Store => providers.Required<IArtifactStoreProvider>("artifact_store");

    [Activity(ActivityName)]
    public async Task<StepOutcome> RunAgentStepAsync(StepCall call)
    {
        var context = ActivityExecutionContext.Current;
        // The step's role picks the runtime instance (LOG 267), else the run's default; in a dry run the dry_run instance stands in (LOG 384).
        // Its name, as resolved, names the step's hook reading and model proxy in its token (LOG 444, 446).
        var instance = providers.NameForRun("agent_runtime", call.Agent?.Runtime, call.DryRun);
        var runtime = (instance is null ? null : providers.Instance("agent_runtime", instance)) as IAgentRuntimeProvider;
        if (runtime is null)
            return new StepOutcome(StepOutcome.CannotAnswer, null, call.Agent?.Runtime is { } mapped && !call.DryRun
                ? $"role_mapping names the agent runtime '{mapped}', which this agent worker does not configure"
                : $"an agent step needs an agent runtime{(call.DryRun ? " for a dry run" : "")}, and one is not configured");
        if (providers.ForRun("sandbox", call.DryRun) is not ISandboxProvider sandboxes || providers.ForRun("vcs", call.DryRun) is not IVcsProvider vcs)
            return new StepOutcome(StepOutcome.CannotAnswer, null, $"an agent step needs a sandbox and a vcs provider{(call.DryRun ? " for a dry run" : "")}, and one is not configured");
        try
        {
            return await new Run(this, call, instance!, runtime, sandboxes, vcs, context).ExecuteAsync();
        }
        catch (StepWorkException e)
        {
            return new StepOutcome(StepOutcome.WorkFailed, null, e.Message);
        }
        catch (StepCannotAnswerException e)
        {
            return new StepOutcome(StepOutcome.CannotAnswer, null, e.Message);
        }
    }

    /// <summary>The sandbox client, put in the artifact store once per worker, then copied into each sandbox.</summary>
    async Task<ArtifactRef> ClientAsync(CancellationToken ct)
    {
        await clientGate.WaitAsync(ct);
        try
        {
            if (clientArtifact is not null)
                return clientArtifact;
            if (options.SandboxClient is not { } path || !File.Exists(path))
                throw new ApplicationFailureException($"the sandbox client {options.SandboxClient} does not exist: publish FeatureFlow.SandboxClient for the sandbox's OS",
                    errorType: "infrastructure");
            await using var stream = File.OpenRead(path);
            return clientArtifact = Must(await Store.PutAsync(stream, ct));
        }
        finally
        {
            clientGate.Release();
        }
    }

    /// <summary>
    /// A provider result's value, or the error thrown by class: a configuration fault stops the step for a person (docs/06
    /// section 1.1), other infrastructure is for Temporal to retry, anything else is a work failure.
    /// </summary>
    static T Must<T>(ProviderResult<T> result, string? what = null)
    {
        if (result.Ok)
            return result.Value!;
        var error = result.Error!;
        var message = (what is null ? "" : what + ": ") + $"{error.Reason}: {error.Message}";
        if (error.Reason == "cannot_answer")
            throw new StepCannotAnswerException(message);
        if (error.IsConfigurationFault)
            throw new StepCannotAnswerException((what is null ? "" : what + ": ") + error.DescribeFault());
        if (error.Class == ProviderErrorClass.Infrastructure)
            throw new ApplicationFailureException(message, errorType: "infrastructure");
        throw new StepWorkException(message);
    }

    /// <summary>One execution of the lifecycle. Its fields are rebuilt from durable state on every activity attempt.</summary>
    sealed partial class Run(AgentActivities owner, StepCall call, string instance, IAgentRuntimeProvider runtime, ISandboxProvider sandboxes, IVcsProvider vcs, ActivityExecutionContext context)
    {
        readonly AgentStepSpec spec = call.Agent!;
        readonly string key = call.Step.IdempotencyKey;
        readonly AgentPaths paths = AgentPaths.Default;
        readonly List<string> events = [];
        readonly CancellationToken ct = context.CancellationToken;
        RepoRef repo = null!;
        string workBranch = "";
        string hiddenRef = "";
        string startRevision = "";
        string baseline = "";
        string? hiddenRevision;
        string lastPushed = "";
        SandboxHandle sandbox = null!;
        bool hasSandbox;
        bool reattached;
        DateTimeOffset deadline = DateTimeOffset.MaxValue;
        WorkingCopyRef copy = null!;
        AgentTask task = null!;
        AgentLimits limits = null!;
        string parentBranch = "";
        RepositoryManifest? manifest;

        /// <summary>The accepted report's artifacts as the agent named them, paths in its output folder.</summary>
        IReadOnlyDictionary<string, string> reportedPaths = new Dictionary<string, string>();
        bool Writes => spec.WriteAccess != "none" && spec.Push;

        public async Task<StepOutcome> ExecuteAsync()
        {
            if (spec.Branches.Count == 0)
                throw new StepCannotAnswerException("the agent step names no repository");
            repo = new RepoRef(spec.Branches.Keys.First());
            workBranch = spec.Branches[repo.FullName];
            hiddenRef = WorkRefs.Hidden(call.Step.WorkRunId ?? call.Step.RunId, call.Step.StepId);
            await RecordAsync(new RecordBatch(AgentSteps:
            [
                new AgentStepRecord(key, call.Step.RunId, spec.WorkflowId, call.Step.StepId, spec.Level, call.Contract, spec.CorrectionTurns, spec.QuestionsMax,
                    (long)spec.QuestionsTimeout.TotalSeconds, DateTimeOffset.UtcNow),
            ]));
            var token = owner.tokens.Issue(new StepClaims(key, call.Step.RunId, spec.WorkflowId, call.Step.StepId, spec.WriteAccess, spec.Tools,
                DateTimeOffset.UtcNow.Add((call.Timeout ?? AgentLimits.DefaultTimeout) + spec.QuestionsTimeout * spec.QuestionsMax + TimeSpan.FromHours(2)).ToUnixTimeSeconds(),
                instance));
            limits = new AgentLimits(call.Timeout, spec.CorrectionTurns, spec.QuestionsTimeout);
            task = new AgentTask(call.Step, call.What, null, call.Inputs, call.Contract)
            {
                Tools = spec.Tools,
                WriteAccess = spec.WriteAccess,
                Engine = new EngineEndpoints(owner.options.AgentUrls, owner.options.ModelBaseUrl, token),
                Paths = paths,
                Questions = spec.QuestionsMax > 0,
                Model = spec.Model,
                Planning = spec.Planning,
            };

            try
            {
                var interrupted = await PrepareAsync();
                deadline = await DeadlineAsync();
                var report = await SuperviseAndCollectAsync(interrupted);
                var outcome = await FinishAsync(report);
                await RevokeAsync();
                return outcome;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested && hasSandbox && context.CancelReason is ActivityCancelReason.CancelRequested or ActivityCancelReason.GoneFromServer)
            {
                // The step was cancelled (a decided join, an abort): stop the agent, keep its commits on the hidden
                // reference for a later attempt, and remove the sandbox. The workflow waits for this to finish.
                // A worker shutting down is not a cancellation of the step: the sandbox is left for the next worker.
                // A run that has gone (it ended without waiting) will not resume the step either.
                await StopEverythingAsync();
                await RevokeAsync();
                throw;
            }
            catch (Exception e) when (e is StepWorkException or StepCannotAnswerException)
            {
                // The attempt has ended: its commits stay on the hidden reference, its sandbox goes, its token is revoked.
                if (hasSandbox)
                    await KeepCommitsAndDisposeAsync();
                await RevokeAsync();
                throw;
            }
        }

        /// <summary>A step's token stops working when its attempt ends (the endpoint refuses a revoked step).</summary>
        Task RevokeAsync() => RecordAsync(new RecordBatch(AgentSteps:
        [
            new AgentStepRecord(key, call.Step.RunId, spec.WorkflowId, call.Step.StepId, spec.Level, call.Contract, spec.CorrectionTurns, spec.QuestionsMax,
                (long)spec.QuestionsTimeout.TotalSeconds, DateTimeOffset.UtcNow, Revoked: true),
        ]));

        /// <summary>
        /// The step's deadline, <c>limits.timeout</c> from its first attempt (default 4 hours), kept in the record store so
        /// a retry after the activity's own timeout does not start the clock again. Time spent on open questions is
        /// added to it (<see cref="PastDeadlineAsync"/>).
        /// </summary>
        async Task<DateTimeOffset> DeadlineAsync()
        {
            if ((await EventsAsync()).FirstOrDefault(e => e.Kind == "deadline") is { } recorded)
                return DateTimeOffset.Parse(recorded.Detail, System.Globalization.CultureInfo.InvariantCulture);
            var at = DateTimeOffset.UtcNow + (call.Timeout ?? AgentLimits.DefaultTimeout);
            await EventAsync("deadline", at.ToString("O"));
            return at;
        }

        /// <summary>
        /// Whether the step is out of time: past its deadline extended by the time any of its questions was open, so a
        /// slow human never fails a step (LOG 106). The questions are read only once the deadline itself has passed.
        /// </summary>
        async Task<bool> PastDeadlineAsync()
        {
            var now = DateTimeOffset.UtcNow;
            return now >= deadline && now >= deadline + await QuestionWaitAsync(now);
        }

        /// <summary>How long one or more of the step's questions has been open, counting overlapping questions once.</summary>
        async Task<TimeSpan> QuestionWaitAsync(DateTimeOffset now)
        {
            var opened = (await EventsAsync()).Where(e => e.Kind == AgentEndpoint.QuestionOpenedEvent)
                .GroupBy(e => e.Detail).ToDictionary(g => g.Key, g => g.Min(e => e.At));
            var questions = Must(await owner.Records.QueryAsync<QuestionRecord>(Queries.Questions, new Dictionary<string, string> { ["step_key"] = key }, ct));
            var spans = questions.Where(q => opened.ContainsKey(q.QuestionId))
                .Select(q => (From: opened[q.QuestionId], To: q.Status == QuestionRecord.Open ? now : q.At))
                .OrderBy(x => x.From);
            var total = TimeSpan.Zero;
            var reached = DateTimeOffset.MinValue;
            foreach (var (from, to) in spans)
            {
                var start = from > reached ? from : reached;
                if (to > start)
                    total += to - start;
                if (to > reached)
                    reached = to;
            }

            return total;
        }

        /// <summary>docs/04 section 1: an agent that ran out of time is a work result. Its commits are kept on the hidden reference.</summary>
        async Task OutOfTimeAsync(AgentSession? session)
        {
            if (session is not null)
                await runtime.StopAsync(session, CancellationToken.None);
            throw new StepWorkException($"the step ran out of time: its limit of {(call.Timeout ?? AgentLimits.DefaultTimeout).TotalMinutes:F0} minutes from {deadline - (call.Timeout ?? AgentLimits.DefaultTimeout):O}, not counting time its questions were open, has passed");
        }

        /// <summary>Creates or re-attaches to the sandbox. Returns whether an earlier attempt's commits were checked out.</summary>
        async Task<bool> PrepareAsync()
        {
            var parent = parentBranch = spec.ParentBranches.GetValueOrDefault(repo.FullName) ?? await DefaultBranchAsync();
            var parentHead = Must(await vcs.ResolveAsync(repo, $"refs/heads/{parent}", ct), "read the parent branch")
                             ?? throw new StepCannotAnswerException($"{repo.FullName} has no branch {parent}");
            var branchRevision = Must(await vcs.ResolveAsync(repo, $"refs/heads/{workBranch}", ct), "read the work branch");
            if (branchRevision is null)
            {
                // The engine creates the run's work branch the first time a step touches the repository (docs/04 section 2).
                var pushed = await vcs.PushAsync(repo, $"refs/heads/{workBranch}", parentHead, null, null, ct);
                if (pushed is { Ok: false, Error.Reason: "base_moved" })
                    // Another step created it meanwhile: this one uses that branch, as it is now.
                    branchRevision = Must(await vcs.ResolveAsync(repo, $"refs/heads/{workBranch}", ct), "read the work branch")
                                     ?? throw new ApplicationFailureException($"{workBranch} in {repo.FullName} was refused as moved, yet does not exist: retried", errorType: "infrastructure");
                else
                {
                    Must(pushed, "create the work branch");
                    events.Add($"created branch {workBranch} at {Revisions.Short(parentHead)}");
                    branchRevision = parentHead;
                }
            }

            // The run's change is what the work branch adds to its parent: from where they part, which is the parent's head
            // only until a sibling merges into it (LOG 193). The work branch's history always holds it, so the checkout does.
            baseline = Must(await vcs.MergeBaseAsync(repo, branchRevision, parentHead, ct), "find where the work branch parts from its parent")
                       ?? throw new StepCannotAnswerException($"{workBranch} shares no history with {parent} in {repo.FullName}");

            startRevision = branchRevision;
            // Where the step started, for a later clean_up route's reset (docs/03 section 4.1).
            await EventAsync("start", $"{repo.FullName} {startRevision}");
            manifest = await ManifestAsync();
            hiddenRevision = Must(await vcs.ResolveAsync(repo, hiddenRef, ct), "read the hidden reference");
            // An earlier attempt's commits are used only when they build on the branch as it is now. A hidden
            // reference behind the branch (the branch moved on, say by a catch-up) would rewind it (LOG 96).
            var useHidden = hiddenRevision is not null && hiddenRevision != startRevision
                            && Must(await vcs.DescendsFromAsync(repo, hiddenRevision, startRevision, ct), "compare the hidden reference with the work branch");
            if (hiddenRevision is not null && hiddenRevision != startRevision && !useHidden)
            {
                // The earlier attempt's commits are kept for a person (docs/04 section 3.7) under a reference of their own
                // before this attempt's pushes replace the hidden reference (LOG 96).
                var kept = WorkRefs.Superseded(call.Step.RunId, call.Step.StepId, hiddenRevision);
                if (Must(await vcs.ResolveAsync(repo, kept, ct), "read the superseded reference") is null)
                    Must(await vcs.PushAsync(repo, kept, hiddenRevision, null, null, ct), "keep the superseded commits");
                events.Add($"hidden reference at {Revisions.Short(hiddenRevision)} does not build on {workBranch} at {Revisions.Short(startRevision)}: not used; kept as {kept}");
                await EventAsync("superseded", $"{hiddenRevision} as {kept}");
            }
            lastPushed = useHidden ? hiddenRevision! : startRevision;
            copy = new WorkingCopyRef(SandboxHandle.None, paths.Checkout);

            var attached = await sandboxes.AttachAsync(key, ct);
            if (attached.Ok && !(await EventsAsync()).Any(e => e.Kind == "sandbox" && e.Detail.StartsWith("created ", StringComparison.Ordinal)))
            {
                // A sandbox whose preparation did not finish is removed and made again.
                await sandboxes.DisposeAsync(attached.Value!, CancellationToken.None);
                attached = ProviderResult<SandboxHandle>.Failure("not_found", "the sandbox was not fully prepared");
            }

            if (attached.Ok)
            {
                sandbox = attached.Value!;
                hasSandbox = true;
                reattached = true;
                copy = copy with { Sandbox = sandbox };
                events.Add("re-attached to the sandbox");
                await EventAsync("sandbox", "re-attached " + sandbox.Id);
                return false;
            }

            if (attached.Error!.Reason != "not_found")
                Must(attached, "attach to the sandbox");
            sandbox = Must(await sandboxes.CreateAsync(new SandboxSpec(key, paths.Home, new Dictionary<string, string>(),
                [paths.Checkout, paths.Output, "/ff/inputs", "/ff/state", "/ff/tmp"], manifest?.Image), ct), "create the sandbox");
            hasSandbox = true;
            copy = copy with { Sandbox = sandbox };
            // Root-owned and read-only. It runs as the agent's user, so its marker and log in /ff/state are hints the
            // agent could write: the engine decides "engine unreachable" from its own records (LOG 98).
            Must(await sandboxes.CopyInAsync(sandbox, await owner.ClientAsync(ct), paths.Client, readOnly: true, ct), "copy in the sandbox client");
            await AgentShellAsync("git config --global user.name 'Feature Flow agent' && git config --global user.email agent@feature-flow.invalid"
                                  + " && git config --global safe.directory '*' && git config --global init.defaultBranch main", "configure git");

            var source = useHidden ? hiddenRevision! : startRevision;
            // The parent branch at its head too, as a local branch of its name: an agent has no remote (F5), and a
            // conflict resolver merges it (LOG 193).
            if (parent != workBranch)
                Must(await vcs.CheckOutAsync(repo, $"refs/heads/{parent}", parentHead, parent, copy, ct), "check out the parent branch");
            Must(await vcs.CheckOutAsync(repo, useHidden ? hiddenRef : $"refs/heads/{workBranch}", source, workBranch, copy, ct), "check out the work branch");
            await ManifestCommandsAsync(manifest?.Setup ?? [], "setup");
            await StageInputsAsync();
            if (spec.WriteAccess == "none")
                Must(await sandboxes.MakeReadOnlyAsync(sandbox, paths.Checkout, ct), "make the checkout read-only");
            events.Add($"sandbox created; checkout of {workBranch} at {Revisions.Short(source)}" + (useHidden ? " from the hidden reference" : ""));
            await EventAsync("sandbox", $"created {sandbox.Id}" + (sandboxes.NetworkAccess is { } access ? $" (network access: {access})" : ""));
            return useHidden;
        }

        /// <summary>
        /// The run's ticket (<c>run.tracker_issue</c>), read from the tracker now and staged read-only as
        /// <c>/ff/inputs/ticket.md</c>, so the agent reads its input without a tracker identity of its own (F5). Null when the
        /// run has no tracker issue. An issue the tracker does not have stops the step for a person: its input cannot be trusted.
        /// </summary>
        async Task<object?> StageTicketAsync()
        {
            if (spec.TrackerIssue is not { } key)
                return null;
            if (owner.Providers.ForRun("tracker", call.DryRun) is not ITrackerProvider tracker)
                throw new StepCannotAnswerException($"the run's tracker issue {key} cannot be read: no tracker provider is configured");
            var read = await tracker.GetIssueAsync(new IssueRef(key), ct);
            if (read is { Ok: false, Error.Reason: "not_found" })
                throw new StepCannotAnswerException($"the run's tracker issue {key} does not exist: {read.Error.Message}");
            var issue = Must(read, $"read the run's tracker issue {key}");
            var text = $"# {issue.Title}\n\n{issue.Body}\n\n---\n\nTracker issue {issue.Ref.Key}, status {issue.Status}" + (issue.Url is null ? "" : $", {issue.Url}") + "\n";
            const string path = "/ff/inputs/ticket.md";
            Must(await sandboxes.CopyInAsync(sandbox, Must(await owner.Store.PutAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), ct)), path, readOnly: true, ct),
                "stage the ticket");
            return new { key = issue.Ref.Key, path };
        }

        /// <summary>The inputs manifest (docs/04 section 3.1): inputs, consumed artifacts and skills staged read-only, the baseline, branches and output folder.</summary>
        async Task StageInputsAsync()
        {
            var staged = new List<object>();
            foreach (var (name, consumed) in spec.Consumed)
            {
                var path = $"/ff/inputs/artifacts/{name}";
                var reference = name == FindingsLedger.ViewName ? await LedgerViewAsync() : new ArtifactRef(consumed);
                Must(await sandboxes.CopyInAsync(sandbox, reference, path, readOnly: true, ct), $"stage artifact {name}");
                staged.Add(new { name, path });
            }

            var skills = new List<object>();
            foreach (var (skill, files) in await SkillsAsync())
                foreach (var (file, text) in files)
                {
                    var put = Must(await owner.Store.PutAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), ct));
                    var path = $"/ff/inputs/skills/{skill}/{file}";
                    Must(await sandboxes.CopyInAsync(sandbox, put, path, readOnly: true, ct), $"stage skill {skill}");
                    if (file == "SKILL.md")
                        skills.Add(new { name = skill, path });
                }

            var ticket = await StageTicketAsync();
            var manifest = new
            {
                step = call.Step.StepId,
                repository = repo.FullName,
                checkout = paths.Checkout,
                work_branch = workBranch,
                parent_branch = parentBranch,
                baseline_commit = baseline,
                output_folder = paths.Output,
                inputs = call.Inputs.ToDictionary(kv => kv.Key, kv => JsonDocument.Parse(JsonOf(kv.Value)).RootElement),
                artifacts = staged,
                skills,
                ticket,
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions { WriteIndented = true });
            Must(await sandboxes.CopyInAsync(sandbox, Must(await owner.Store.PutAsync(new MemoryStream(bytes), ct)), paths.InputsManifest, readOnly: true, ct),
                "stage the inputs manifest");
        }

        /// <summary>An input value as JSON. Inputs reach the activity as YAML plain text, which is JSON for scalars, lists and maps.</summary>
        static string JsonOf(string plain)
        {
            try
            {
                using var _ = JsonDocument.Parse(plain);
                return plain;
            }
            catch (JsonException)
            {
                return JsonSerializer.Serialize(plain);
            }
        }

        /// <summary>The step's skills, each a folder of files from the run's library lock.</summary>
        async Task<List<(string Name, List<(string File, string Text)> Files)>> SkillsAsync()
        {
            var list = new List<(string, List<(string, string)>)>();
            if (spec.Skills.Count == 0)
                return list;
            var lockDocument = JsonSerializer.Deserialize<LibraryLock>(await TextAsync(spec.LockRef), Json)!;
            foreach (var reference in spec.Skills.Select(LibraryReference.TryParse).OfType<LibraryReference>())
            {
                var library = lockDocument.Libraries.FirstOrDefault(l => l.Name == reference.Library);
                if (library is null)
                    continue;
                var prefix = $"skills/{reference.Name}/";
                var files = new List<(string, string)>();
                foreach (var (path, hash) in library.Files.Where(f => f.Key.StartsWith(prefix, StringComparison.Ordinal)))
                    files.Add((path[prefix.Length..], await TextAsync(hash)));
                list.Add((reference.Name, files));
            }

            return list;
        }

        async Task<string> TextAsync(string reference)
        {
            await using var stream = Must(await owner.Store.GetAsync(new ArtifactRef(reference), ct));
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return await reader.ReadToEndAsync(ct);
        }

        /// <summary>The first prompt: the library's reporting preamble, where the step's files are, why it runs again, the run context, and the rendered task.</summary>
        async Task<string> PromptAsync(bool interrupted)
        {
            var preamble = await PreambleAsync();
            var text = new StringBuilder();
            if (preamble is not null)
                text.Append(preamble.TrimEnd()).Append("\n\n");
            text.Append("## This step\n\n")
                .Append($"- Your working directory is the checkout of `{repo.FullName}` on branch `{workBranch}`: `{paths.Checkout}`.")
                .Append(spec.WriteAccess == "none" ? " It is read-only.\n" : "\n")
                .Append($"- Your output folder is `{paths.Output}`.\n")
                .Append($"- The inputs manifest is `{paths.InputsManifest}`.\n");
            if (interrupted)
                text.Append("- An earlier attempt of this step was interrupted. Its commits are already in the checkout: continue from them.\n");
            if (spec.Causes is { } causes)
                text.Append('\n').Append(causes.TrimEnd()).Append('\n');
            if (spec.RunContext is { } context)
                text.Append('\n').Append(context.TrimEnd()).Append('\n');
            if (spec.Planning is { } planning)
                text.Append('\n').Append(PlanningAuthority(planning)).Append('\n');
            text.Append('\n').Append(call.Agent!.TaskText ?? $"Do the work of the {call.What} role.");
            return text.ToString();
        }

        /// <summary>The run-context paragraph of a step with <c>planning</c> (design note s5), its parts as its grant has them.</summary>
        static string PlanningAuthority(Model.Plans.PlanningGrant planning)
        {
            var self = planning.Targets.Contains(AgentEndpoint.Self);
            var parent = planning.Targets.Contains(AgentEndpoint.Parent);
            var plans = (self, parent) switch
            {
                (true, true) => "this run's plan and to the plan of the run that started it",
                (false, true) => "the plan of the run that started this one",
                _ => "this run's plan",
            };
            var text = new StringBuilder("## Planning authority\n\n")
                .Append($"You may propose a small change to {plans} with the engine tools `inspect_plan` and `propose_patch`, when the work needs ")
                .Append("something the plan did not foresee: a step to add, a route to change. For a larger change, to the requirements or the delivery plan, ")
                .Append("report `blocked` and say why: the planner revises the plan. You never change a step's role. A change to a protected step, or one ")
                .Append("that would leave it unrun, needs a person.");
            if (planning.Review == "required")
                text.Append(" Every proposal is reviewed by a person before it applies.");
            text.Append("\n\nA proposal takes effect only when you report. Finish your work and call `report` with your outcome as usual.");
            if (self)
                text.Append(" If the change is applied, the run continues at its `resume_at` instead of your outcome's route; if a person rejects it, ")
                    .Append("your outcome's route is followed.");
            if (parent)
                text.Append(" A change to the parent's plan goes to the parent run, which decides it; this run continues by your outcome.");
            return text.ToString();
        }

        async Task<string?> PreambleAsync()
        {
            if (spec.TaskLibrary is null)
                return null;
            var lockDocument = JsonSerializer.Deserialize<LibraryLock>(await TextAsync(spec.LockRef), Json)!;
            var library = lockDocument.Libraries.FirstOrDefault(l => l.Name == spec.TaskLibrary);
            return library?.Files.TryGetValue("prompts/reporting_preamble.md", out var hash) == true ? await TextAsync(hash) : null;
        }

        async Task<IReadOnlyList<AgentEventRecord>> EventsAsync() =>
            Must(await owner.Records.QueryAsync<AgentEventRecord>(Queries.AgentEvents, new Dictionary<string, string> { ["step_key"] = key }, ct));

        async Task<IReadOnlyList<ReportRecord>> ReportsAsync() =>
            Must(await owner.Records.QueryAsync<ReportRecord>(Queries.Reports, new Dictionary<string, string> { ["step_key"] = key }, ct));

        /// <summary>
        /// The run's ledger view as the step starts (LOG 63): every finding of this run and its children, with its ledger id
        /// and state, in the <c>findings_report</c> shape. Recorded as an event, so the timeline says what the agent was shown.
        /// </summary>
        async Task<ArtifactRef> LedgerViewAsync()
        {
            var ledger = Must(await owner.Records.QueryAsync<FindingRecord>(Queries.Findings, new Dictionary<string, string> { ["run_id"] = call.Step.RunId }, ct));
            var view = Must(await owner.Store.PutAsync(new MemoryStream(Encoding.UTF8.GetBytes(ArtifactShapes.WriteLibrary(FindingsLedger.View(ledger)))), ct),
                "store the ledger view");
            await EventAsync("findings_ledger", $"{ledger.Count} findings, {ledger.Count(f => f.State == FindingStates.Open)} open: {view.Id}");
            return view;
        }

        async Task RecordAsync(RecordBatch batch) => Must(await owner.Records.AppendAsync(batch, CancellationToken.None));

        Task EventAsync(string kind, string detail) => RecordAsync(new RecordBatch(AgentEvents: [new AgentEventRecord(key, kind, detail, DateTimeOffset.UtcNow)]));

        /// <summary>
        /// Starts or re-attaches to the session, supervises it, and collects a report, continuing the session with
        /// the errors of a rejected report while correction turns remain. The record store's session events say
        /// which session is current, so a new worker picks up where the last left off.
        /// </summary>
        async Task<StepReport> SuperviseAndCollectAsync(bool interrupted)
        {
            var (session, number, message) = await LatestSessionAsync();
            AgentSession? running = null;
            if (await PastDeadlineAsync())
                await OutOfTimeAsync(null);
            if (session is not null && message is null && reattached)
            {
                var attached = await runtime.AttachAsync(sandbox, task with { Session = number }, ct);
                if (attached.Ok)
                    running = attached.Value;
                else
                    message = Interrupted;
            }
            else if (session is not null && !reattached)
                // A new sandbox holds no session to resume: a fresh session, told the attempt was interrupted (docs/04 section 3.2).
                message = Interrupted;

            if (message == Interrupted)
                await CheckResumesAsync();
            var continuations = 0;
            var fresh = !reattached;
            while (true)
            {
                if (running is null)
                {
                    if (number == 0 || fresh)
                    {
                        number++;
                        // docs/03 section 6.3 (P7): the rendered task is stored as an artifact and its hash recorded with the attempt.
                        var prompt = await PromptAsync(interrupted || number > 1);
                        var stored = Must(await owner.Store.PutAsync(new MemoryStream(Encoding.UTF8.GetBytes(prompt)), ct), "store the prompt");
                        events.Add($"prompt of session {number}: {stored.Id}");
                        await EventAsync("prompt", stored.Id);
                        // Indexed as it is stored, so a person reads it like any artifact (LOG 393).
                        await RecordAsync(new RecordBatch(Artifacts: [new ArtifactRecord(call.Step.RunId, call.Step.StepId, call.Step.Execution, ArtifactNames.Prompt(number), ArtifactNames.PromptType,
                            stored.Id, null, false, DateTimeOffset.UtcNow)]));
                        running = Must(await runtime.StartAsync(sandbox, task with { Session = number, TaskText = prompt }, limits, ct), "start the agent");
                        fresh = false;
                    }
                    else
                    {
                        number++;
                        running = Must(await runtime.ContinueAsync(sandbox, task with { Session = number }, limits, message!, ct), "continue the session");
                    }

                    await EventAsync("session", $"{number} started");
                    // docs/08 section 6.1: the record names the runtime instance and model each step ran on (LOG 267).
                    events.Add($"session {number} started on runtime {spec.Runtime ?? owner.Providers.Instances("agent_runtime").FirstOrDefault().Name}"
                               + $" with model {spec.Model ?? "of the runtime"}");
                }

                await SuperviseAsync(running, number);
                var result = Must(await runtime.GetResultAsync(running, ct), "read the session's result");
                if (result.End == SessionEnd.EngineUnreachable && await LastContactAsync() is { } contact
                    && DateTimeOffset.UtcNow - contact < (result.QuietWindow ?? TimeSpan.FromSeconds(60)))
                    // The marker is the agent's to write: the engine believes an outage only when its own records show
                    // no call from the step for as long as the client holds before it gives up (LOG 98).
                    result = result with
                    {
                        End = SessionEnd.Failed,
                        Detail = $"the session claimed the engine was unreachable, but the engine took a call from it at {contact:O}",
                    };
                if (result.End == SessionEnd.Failed && await RefusedModelRequestsAsync() is { } refused)
                    // A runtime may print a refusal as text it does not parse (LOG 499): the engine's own model records decide.
                    result = result with { End = SessionEnd.ModelRefused, Detail = refused + (result.Detail is { Length: > 0 } said ? $"; the runtime said: {Trim(said)}" : "") };
                await EventAsync("session", $"{number} ended {result.End}");
                if (result.Transcript is { } transcript)
                {
                    events.Add($"transcript of session {number}: {transcript}");
                    // Indexed before the session's end is judged, so a failed attempt's transcript is listed too (LOG 393).
                    await RecordAsync(new RecordBatch(Artifacts: [new ArtifactRecord(call.Step.RunId, call.Step.StepId, call.Step.Execution, ArtifactNames.Transcript(number),
                        ArtifactNames.TranscriptType, transcript, null, false, DateTimeOffset.UtcNow)]));
                }
                await PushCommitsAsync();
                if (result.End is SessionEnd.ModelUnreachable or SessionEnd.EngineUnreachable or SessionEnd.Lost)
                    throw new ApplicationFailureException($"the session stopped resumably: {result.Detail}", errorType: "infrastructure");
                if (result.End == SessionEnd.ModelRefused)
                    throw new StepCannotAnswerException($"the model refused the step's requests, a configuration fault: {result.Detail}");

                var reports = await ReportsAsync();
                var rejected = reports.Count(r => !r.Accepted);
                StepReport? candidate = null;
                // The last report counts (docs/04 section 3.3), so a report the engine rejected after accepting it is not taken.
                if (reports.LastOrDefault() is { Accepted: true, Report: { } accepted })
                    candidate = accepted;
                else if (result.Report is { } own)
                    candidate = own;

                if (candidate is not null)
                {
                    var (stored, problems) = await CheckArtifactsAsync(candidate);
                    if (problems.Count == 0)
                    {
                        reportedPaths = candidate.Artifacts;
                        return candidate with { Artifacts = stored };
                    }
                    // An artifact that breaks its type is rejected like a report, from the same allowance of correction turns.
                    var all = await ReportsAsync();
                    await RecordAsync(new RecordBatch(Reports: [new ReportRecord(key, all.Count + 1, false, null, problems, DateTimeOffset.UtcNow)]));
                    rejected = all.Count(r => !r.Accepted) + 1;
                    if (rejected > spec.CorrectionTurns)
                        throw new StepWorkException($"the report was rejected {rejected} times; the attempt has failed: its artifacts still break their types: " +
                                                    string.Join("; ", problems.Take(5)));
                    message = "The engine checked the artifacts you reported against their types and found errors:\n" +
                              string.Join("\n", problems.Select(e => "- " + e)) + "\n" +
                              $"Fix the files in your output folder and call report again " +
                              $"(correction turn {rejected} of {spec.CorrectionTurns}).";
                    running = null;
                    continue;
                }

                if (rejected > spec.CorrectionTurns)
                    throw new StepWorkException($"the report was rejected {rejected} times; the attempt has failed: " +
                                                string.Join("; ", reports.LastOrDefault(r => !r.Accepted)?.Errors ?? []));
                if (rejected > 0 && reports.Last() is { Accepted: false } last && continuations++ < spec.CorrectionTurns)
                {
                    // The agent stopped after a rejection without correcting: give it the errors in the same session.
                    message = $"The engine rejected your report:\n{string.Join("\n", last.Errors.Select(e => "- " + e))}\nFix what it names and call report again.";
                    running = null;
                    continue;
                }

                throw new StepWorkException("the agent ended without reporting" + (result.Detail is { Length: > 0 } d ? $" ({result.End}: {Trim(d)})" : ""));
            }
        }

        /// <summary>The last time the agent worker took a call for this step: a hook, a model request or a report.</summary>
        async Task<DateTimeOffset?> LastContactAsync()
        {
            var calls = (await EventsAsync()).Where(e => e.Kind.StartsWith("hook_", StringComparison.Ordinal) || e.Kind == "model").Select(e => e.At)
                .Concat((await ReportsAsync()).Select(r => r.At)).ToList();
            return calls.Count == 0 ? null : calls.Max();
        }

        /// <summary>
        /// The model requests the proxy recorded since the last session ended, when there is at least one and the model's
        /// upstream answered every one 401 or 403 (LOG 499); otherwise null. The proxy's own refusals are 404, 502 and 503,
        /// so a 401 or 403 is the upstream's. A 429 is a limit, not a configuration fault, and any accepted request means
        /// the key works.
        /// </summary>
        async Task<string?> RefusedModelRequestsAsync()
        {
            var all = await EventsAsync();
            var since = all.Select((e, i) => (e, i)).LastOrDefault(x => x.e.Kind == "session" && x.e.Detail.Contains(" ended ", StringComparison.Ordinal)).i;
            var requests = all.Skip(since).Where(e => e.Kind == "model").Select(e => e.Detail).ToList();
            static bool Refused(string detail) => detail.Split(' ') is [_, _, "401" or "403", ..];
            return requests.Count > 0 && requests.All(Refused)
                ? $"the model's upstream refused all {requests.Count} of the session's requests ({requests[^1].Split(' ')[2]})"
                : null;
        }

        const string Interrupted ="Your previous session was interrupted. Carry on with the task from where you were.";

        /// <summary>At most this many resumes in a row without progress, and this many in all (LOG 98).</summary>
        public const int ResumesWithoutProgress = 5;

        public const int Resumes = 20;

        /// <summary>
        /// A resume is free only when the stopped session made progress: a tool call or a pushed commit (docs/04 section
        /// 3.2). Past the caps the step stops for a person, rather than resuming for ever.
        /// </summary>
        async Task CheckResumesAsync()
        {
            var all = await EventsAsync();
            var stops = new List<bool>();
            for (var i = 0; i < all.Count; i++)
            {
                if (all[i].Kind != "session" || !all[i].Detail.EndsWith(SessionEnd.ModelUnreachable, StringComparison.Ordinal)
                    && !all[i].Detail.EndsWith(SessionEnd.EngineUnreachable, StringComparison.Ordinal) && !all[i].Detail.EndsWith(SessionEnd.Lost, StringComparison.Ordinal))
                    continue;
                var number = all[i].Detail.Split(' ')[0];
                var started = all.Take(i).LastOrDefault(e => e is { Kind: "session" } && e.Detail == $"{number} started");
                var startIndex = started is null ? 0 : all.ToList().IndexOf(started);
                stops.Add(all.Skip(startIndex).Take(i - startIndex).Any(e => e.Kind is "hook_pre_tool_use" or "pushed"));
            }

            var trailing = stops.AsEnumerable().Reverse().TakeWhile(p => !p).Count();
            if (trailing >= ResumesWithoutProgress)
                throw new StepCannotAnswerException($"the agent's session stopped {trailing} times in a row without progress; a person must look");
            if (stops.Count >= Resumes)
                throw new StepCannotAnswerException($"the agent's session stopped {stops.Count} times; a person must look");
        }

        static string Trim(string text) => text.Length > 300 ? text[..300] + "..." : text;

        /// <summary>The current session from the record store: its number, and the message to continue it with when it ended resumably.</summary>
        async Task<(string? Session, int Number, string? Message)> LatestSessionAsync()
        {
            var sessions = (await EventsAsync()).Where(e => e.Kind == "session").Select(e => e.Detail.Split(' ')).ToList();
            if (sessions.Count == 0)
                return (null, 0, null);
            var last = sessions.Last();
            var number = int.Parse(last[0], System.Globalization.CultureInfo.InvariantCulture);
            if (last[1] == "started")
                return ($"{number}", number, null);
            // A session that stopped resumably is continued in a new one; one that ended otherwise is collected again.
            return last.ElementAtOrDefault(2) is SessionEnd.ModelUnreachable or SessionEnd.EngineUnreachable or SessionEnd.Lost
                ? ($"{number}", number, Interrupted)
                : ($"{number}", number, null);
        }

        /// <summary>
        /// Heartbeats, records the session's activity and pushes new commits to the hidden reference until the session ends
        /// (docs/02 section 4.3). Activity is appended at most every <see cref="AgentWorkerOptions.ActivityFlush"/> and when
        /// the session ends; entries past <see cref="ActivityCap"/> are one <c>truncated</c> entry. A new worker reads the
        /// output again from its start, and its entries keep their numbers, so the store keeps each once.
        /// </summary>
        async Task SuperviseAsync(AgentSession session, int number)
        {
            var nextPush = DateTimeOffset.UtcNow + owner.options.CommitInterval;
            var flush = owner.options.ActivityFlush ?? DefaultActivityFlush;
            var nextFlush = DateTimeOffset.UtcNow + flush;
            var pending = new List<ActivityRecord>();
            var truncated = false;

            // Activity is for display, and the transcript supersedes it: a failed write is logged and kept for the next
            // flush, never the step's failure. pending is bounded already: a session makes at most ActivityCap entries and one truncated.
            async Task FlushAsync()
            {
                nextFlush = DateTimeOffset.UtcNow + flush;
                if (pending.Count == 0)
                    return;
                var appended = await owner.Records.AppendAsync(new RecordBatch(Activity: pending.ToList()), CancellationToken.None);
                if (appended.Ok)
                    pending.Clear();
                else
                    context.Logger.LogWarning("Could not record {Count} activity entries of {Step} session {Session}; retrying at the next flush: {Reason}: {Message}",
                        pending.Count, key, number, appended.Error!.Reason, appended.Error.Message);
            }

            while (true)
            {
                context.Heartbeat();
                var progress = Must(await runtime.GetProgressAsync(session, ct), "read the session's progress");
                foreach (var entry in progress.Activity)
                    if (entry.Sequence <= ActivityCap)
                        pending.Add(new ActivityRecord(call.Step.RunId, call.Step.StepId, call.Step.Execution, number, entry.Sequence, entry.Kind, entry.CallId,
                            entry.Name, entry.Text, entry.Detail, entry.Failed, entry.At ?? DateTimeOffset.UtcNow));
                    else if (!truncated)
                    {
                        truncated = true;
                        pending.Add(new ActivityRecord(call.Step.RunId, call.Step.StepId, call.Step.Execution, number, int.MaxValue, ActivityKinds.Truncated,
                            null, null, null, null, false, DateTimeOffset.UtcNow));
                    }

                if (progress.Finished || DateTimeOffset.UtcNow >= nextFlush)
                    await FlushAsync();
                if (progress.Finished)
                    return;
                if (await PastDeadlineAsync())
                {
                    await FlushAsync();
                    await PushCommitsAsync();
                    await OutOfTimeAsync(session);
                }
                if (DateTimeOffset.UtcNow >= nextPush)
                {
                    await PushCommitsAsync();
                    nextPush = DateTimeOffset.UtcNow + owner.options.CommitInterval;
                }

                await Task.Delay(owner.options.PollInterval ?? TimeSpan.FromSeconds(1), ct);
            }
        }

        /// <summary>Pushes commits the working copy has beyond the last push to the hidden reference, as a bundle, with the expected old revision.</summary>
        async Task PushCommitsAsync()
        {
            if (!Writes)
                return;
            var head = await vcs.GetRevisionAsync(copy, ct);
            if (!head.Ok || head.Value == lastPushed)
                return;
            var bundle = Must(await vcs.FetchCommitsAsync(copy, lastPushed, ct), "take the commits out of the sandbox");
            Must(await vcs.PushAsync(repo, hiddenRef, bundle.Head, bundle, hiddenRevision, ct), "push to the hidden reference");
            hiddenRevision = lastPushed = bundle.Head;
            events.Add($"pushed {Revisions.Short(bundle.Head)} to {hiddenRef}");
            await EventAsync("pushed", $"{bundle.Head} to {hiddenRef}");
        }

        /// <summary>
        /// Commits leftovers (unless <c>on_uncommitted: fail</c>), checks a read-only role committed nothing, pushes, checks no
        /// reported artifact was committed, moves the work branch once, copies the artifacts out, publishes the engine's
        /// outputs, and removes the sandbox.
        /// </summary>
        async Task<StepOutcome> FinishAsync(StepReport report)
        {
            if (spec.WriteAccess != "none")
            {
                if (Must(await vcs.IsDirtyAsync(copy, ct), "read the checkout's state"))
                {
                    if (spec.OnUncommitted == "fail")
                        throw new StepWorkException("the agent left uncommitted changes and the step has on_uncommitted: fail");
                    var committed = Must(await vcs.CommitAllAsync(copy, $"Uncommitted changes left by {call.Step.StepId}", ct), "commit leftovers");
                    events.Add($"committed leftovers as {Revisions.Short(committed ?? "")}");
                }
            }

            var head = Must(await vcs.GetRevisionAsync(copy, ct), "read the checkout's revision");
            if (Writes && head != startRevision && manifest is { AfterChanges.Count: > 0 })
            {
                // docs/04 section 3.1, step 6: the step committed, so the manifest's after_changes commands run, and what
                // they change is committed as part of the step.
                await ManifestCommandsAsync(manifest.AfterChanges, "after_changes");
                if (Must(await vcs.CommitAllAsync(copy, $"Changes by after_changes for {call.Step.StepId}", ct), "commit after_changes") is { } formatted)
                {
                    events.Add($"committed after_changes as {Revisions.Short(formatted)}");
                    head = formatted;
                }
            }

            if (spec.WriteAccess == "none" && head != startRevision)
                throw new StepWorkException("a role with no write access committed: nothing it changed is kept");
            await PushCommitsAsync();
            if (Writes && head != startRevision)
                await RefuseCommittedArtifactsAsync(head);

            // The artifacts were copied out and checked when the report was taken (CheckArtifactsAsync): the output folder is not read again.
            var artifacts = new Dictionary<string, string>(report.Artifacts, StringComparer.Ordinal);
            foreach (var (name, reference) in artifacts)
                events.Add($"artifact {name}: {reference}");

            var outputs = report.Outputs.ToDictionary(kv => kv.Key, kv => kv.Value);
            var commits = head == startRevision ? 0 : Must(await vcs.CountCommitsAsync(copy, startRevision, head, ct), "count the step's commits");
            var changed = Must(await vcs.ChangedFilesAsync(copy, baseline, head, ct), "list the changed files");
            var stepEvents = await EventsAsync();
            var opened = stepEvents.Where(e => e.Kind == "hook_post_tool_use" && e.Detail.Contains(' ', StringComparison.Ordinal))
                .Select(e => Relative(e.Detail[(e.Detail.IndexOf(' ', StringComparison.Ordinal) + 1)..])).ToHashSet(StringComparer.Ordinal);
            var hooked = stepEvents.Any(e => e.Kind == "hook_pre_tool_use");
            if (call.Contract.OutputTypes.ContainsKey("commits"))
                outputs["commits"] = commits.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (call.Contract.OutputTypes.ContainsKey("changed_files_unread"))
                outputs["changed_files_unread"] = changed.Count(f => !opened.Contains(f)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (call.Contract.OutputTypes.ContainsKey("coverage_known"))
                outputs["coverage_known"] = hooked ? "true" : "false";
            events.Add($"engine outputs: commits={commits} changed_files_unread={changed.Count(f => !opened.Contains(f))} coverage_known={(hooked ? "true" : "false")}");

            if (Writes && head != startRevision)
            {
                // The work branch moves once, to the final commit (docs/04 section 3.1, step 7), and only forward: the
                // final commit must build on the branch as the step found it (LOG 96).
                if (!Must(await vcs.DescendsFromAsync(repo, head, startRevision, ct), "compare the final commit with the work branch"))
                    throw new StepWorkException($"the final commit {Revisions.Short(head)} does not build on {workBranch} at {Revisions.Short(startRevision)}; the branch is not moved");
                Must(await vcs.PushAsync(repo, $"refs/heads/{workBranch}", head, null, startRevision, ct), "move the work branch");
                events.Add($"moved {workBranch} to {Revisions.Short(head)}");
                await EventAsync("moved", $"{workBranch} to {head}");
            }

            // The sandbox client's log of its calls to the engine, kept for diagnosis (reconnections, held hooks).
            if (await sandboxes.CopyOutAsync(sandbox, "/ff/state/client.jsonl", ct) is { Ok: true } log)
                events.Add($"sandbox client log: {log.Value!.Id}");
            await sandboxes.DisposeAsync(sandbox, CancellationToken.None);
            return new StepOutcome(StepOutcome.Reported, report with { Outputs = outputs, Artifacts = artifacts }, null, events);
        }

        string Relative(string path) => path.StartsWith(paths.Checkout + "/", StringComparison.Ordinal) ? path[(paths.Checkout.Length + 1)..] : path;

        /// <summary>
        /// An artifact lives only in the output folder (LOG 514). The attempt fails when the step's net change since it started
        /// (the agent's commits, the sandbox <c>checkpoint</c> tool's and the engine's leftover commit alike) writes a file at
        /// the checkout-relative path of an artifact it reported: <c>claims.yaml</c> committed at the checkout's root. Its
        /// commits stay on the hidden reference, so the next attempt removes the file. A path counts only if the work branch
        /// changed it from where it now parts from its parent, so a file brought in by merging the parent is not the step's, and
        /// only if it is a file at the step's final commit, so a step that deletes one is not refused.
        /// </summary>
        async Task RefuseCommittedArtifactsAsync(string head)
        {
            var reported = reportedPaths.Values.Select(p => p.StartsWith("./", StringComparison.Ordinal) ? p[2..] : p).ToHashSet(StringComparer.Ordinal);
            var changed = Must(await vcs.ChangedFilesAsync(copy, startRevision, head, ct), "list the step's changed files").Where(reported.Contains).ToList();
            if (changed.Count == 0)
                return;
            var parentHead = Must(await vcs.ResolveAsync(repo, $"refs/heads/{parentBranch}", ct), "read the parent branch");
            if (parentHead is not null && Must(await vcs.MergeBaseAsync(repo, head, parentHead, ct), "find where the step's commit parts from its parent") is { } parts)
                changed = changed.Intersect(Must(await vcs.ChangedFilesAsync(copy, parts, head, ct), "list the work branch's changed files")).ToList();
            var written = Must(await vcs.FilesAtAsync(copy, head, changed, ct), "read the step's final commit");
            if (written.Count > 0)
                throw new StepWorkException($"the step's commits add {string.Join(", ", written)} to the checkout, which it also reported as an artifact; " +
                                            $"artifacts live only in the output folder {paths.Output} and are never committed: remove {(written.Count == 1 ? "it" : "them")} from the branch");
        }

        async Task KeepCommitsAndDisposeAsync()
        {
            try
            {
                await PushCommitsAsync();
            }
            catch (Exception e) when (e is ApplicationFailureException or StepWorkException or StepCannotAnswerException)
            {
            }

            await sandboxes.DisposeAsync(sandbox, CancellationToken.None);
        }

        async Task StopEverythingAsync()
        {
            var (session, number, _) = await LatestSessionAsync();
            if (session is not null && (await runtime.AttachAsync(sandbox, task with { Session = Math.Max(number, 1) }, CancellationToken.None)) is { Ok: true } running)
                await runtime.StopAsync(running.Value!, CancellationToken.None);
            try
            {
                var head = await vcs.GetRevisionAsync(copy, CancellationToken.None);
                if (Writes && head.Ok && head.Value != lastPushed)
                {
                    var bundle = await vcs.FetchCommitsAsync(copy, lastPushed, CancellationToken.None);
                    if (bundle.Ok)
                        await vcs.PushAsync(repo, hiddenRef, bundle.Value!.Head, bundle.Value, hiddenRevision, CancellationToken.None);
                }
            }
            finally
            {
                await sandboxes.DisposeAsync(sandbox, CancellationToken.None);
                await EventAsync("cancelled", "the step was cancelled; its sandbox was removed");
            }
        }

        /// <summary>
        /// The parent branch of a run that is not a child: the repository's default branch, read from the code host
        /// (M4 follow-up 3). An installation with no code host provider keeps M4's <c>main</c>.
        /// </summary>
        async Task<string> DefaultBranchAsync()
        {
            if (owner.Providers.ForRun("code_host", call.DryRun) is not ICodeHostProvider host)
            {
                events.Add("no code host is configured: the parent branch is taken to be main");
                return "main";
            }

            return Must(await host.GetDefaultBranchAsync(repo, ct), "read the default branch");
        }

        /// <summary>The repository manifest at the work branch as the step found it, read through the code host and recorded by hash (RW11).</summary>
        async Task<RepositoryManifest?> ManifestAsync()
        {
            if (owner.Providers.ForRun("code_host", call.DryRun) is not ICodeHostProvider host)
                return null;
            if (Must(await host.ReadFileAsync(repo, RepositoryManifest.FileName, startRevision, ct), "read the repository manifest") is not { } file)
                return null;
            RepositoryManifest read;
            try
            {
                read = RepositoryManifest.Parse(file.Content, file.Hash, $"{repo.FullName}:{RepositoryManifest.FileName} at {Revisions.Short(startRevision)}");
            }
            catch (FormatException e)
            {
                throw new StepCannotAnswerException(e.Message);
            }

            await EventAsync("manifest", $"{repo.FullName} {file.Hash} at {startRevision}");
            return read;
        }

        /// <summary>The manifest's <c>setup</c> or <c>after_changes</c> commands, in the checkout as the agent's user. A failing one fails the attempt.</summary>
        async Task ManifestCommandsAsync(IReadOnlyList<string> commands, string section)
        {
            foreach (var command in commands)
            {
                var run = Must(await sandboxes.RunAsync(sandbox, new SandboxCommand(["sh", "-c", command], null, paths.Checkout), $"{key}/{section}/{Guid.NewGuid():N}", ct,
                    TimeSpan.FromMinutes(30)), $"run {section}");
                if (run.Exit != 0)
                    throw new StepWorkException($"the manifest's {section} command '{command}' exited {run.Exit}: {Trim(run.Output)}");
                events.Add($"{section}: {command}");
            }
        }

        async Task AgentShellAsync(string script, string what)
        {
            var run = Must(await sandboxes.RunAsync(sandbox, new SandboxCommand(["sh", "-c", script]), $"{key}/{Guid.NewGuid():N}", ct), what);
            if (run.Exit != 0)
                throw new ApplicationFailureException($"could not {what} in the sandbox: {run.Output.Trim()}", errorType: "infrastructure");
        }
    }
}
