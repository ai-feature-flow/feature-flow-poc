using System.Text;
using System.Text.Json;
using FeatureFlow.Api.Contracts;
using FeatureFlow.Interpreter;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Model.Yaml;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Validation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Exceptions;
using RunView = FeatureFlow.Api.Contracts.RunView;
using WaitView = FeatureFlow.Api.Contracts.WaitView;
using WaitKind = FeatureFlow.Api.Contracts.WaitKind;

namespace FeatureFlow.Api;

public static partial class ApiApp
{
    /// <summary>Runs: start, list and show.</summary>
    static void MapRuns(WebApplication app, Handlers api)
    {
        app.MapPost("/runs", (Delegate)((HttpContext c) => api.Guard(c, caller => api.StartAsync(c, caller))))
            .Taking<StartRunRequest>().Described<StartRunResponse>("startRun", 201, 400, 403, 409, 503);
        app.MapGet("/runs", (Delegate)((HttpContext c) => api.Guard(c, caller => api.ListAsync(c, caller))))
            .Described<RunList>("listRuns", 200);
        app.MapGet("/runs/{id}", (HttpContext c, string id, string? after) => api.Guard(c, caller => api.ShowAsync(c, caller, id, after)))
            .Described<RunDetail>("getRun", 200, 404);
    }

    sealed partial class Handlers
    {
        /// <summary>A plain branch name: not a full reference, no spaces or Git's forbidden characters, no empty or dot-led parts.</summary>
        static bool ValidBranch(string name) =>
            name.Length is > 0 and <= 200 && !name.StartsWith("refs/", StringComparison.Ordinal) && !name.EndsWith('/') && !name.EndsWith(".lock", StringComparison.Ordinal)
            && !name.Contains("..", StringComparison.Ordinal) && !name.Contains("@{", StringComparison.Ordinal)
            && name.All(c => c > ' ' && c != 127 && c is not ('~' or '^' or ':' or '?' or '*' or '[' or '\\'))
            && name.Split('/').All(part => part.Length > 0 && !part.StartsWith('.'));

        public async Task<IResult> StartAsync(HttpContext context, Caller caller)
        {
            var (body, malformed) = await BodyAsync<StartRunRequest>(context);
            if (body is null)
                return malformed!;
            var template = body.Template;
            if (LibraryReference.TryParse(template) is null)
                return Error(400, LibraryReference.ConstraintRefusal(template) ?? "template must be a template reference, such as std:templates/ticket_delivery");
            var repositories = body.Repositories ?? [];
            // Starting a run steers work in its repositories (LOG 219); a run is in at most one team's scope (LOG 217).
            if (Approval.MoreThanOneTeam(services.Organisation, repositories) is { } teams)
                return Error(400, teams);
            var scope = ScopeOf(repositories);
            if (Refuse(caller, scope, [PeopleRoles.Steerer], "start a run") is { } refused)
                return refused;
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, value) in body.Parameters ?? new Dictionary<string, string>())
            {
                // Each value is JSON text, so 3, true and "text" keep their types.
                try
                {
                    using var _ = JsonDocument.Parse(value);
                }
                catch (JsonException)
                {
                    return Error(400, $"parameters.{name} must be JSON text, such as \"\\\"ACME-12\\\"\", \"3\" or \"true\"");
                }

                parameters[name] = value;
            }

            var dryRun = body.DryRun;
            // The branch the run's work branch starts from and merges into (LOG 137); default the repository's default branch.
            var parentBranch = body.ParentBranch;
            if (parentBranch is not null && !ValidBranch(parentBranch))
                return Error(400, $"parent_branch must be a branch name, such as ff/epic/billing, not '{parentBranch}'");
            // The run's tracker issue (run.tracker_issue): its input, read from the tracker, and where declarative updates go.
            // A template that names its tracker parameter gives it from that parameter (LOG 501).
            static bool NotAKey(string? issue) => issue is not null && (issue.Length is 0 or > 200 || issue.Any(char.IsControl));
            const string keyRefusal = "tracker_issue must be a tracker key, such as ACME-12 or owner/repo#12";
            if (NotAKey(body.TrackerIssue))
                return Error(400, keyRefusal);
            var handOver = services.Installation.ContinueAsNewEvents;
            if (body.ContinueAsNewEvents is { } requested)
            {
                // A run's own hand-over threshold is an administrator's override (LOG 87), and never below the floor.
                if (Refuse(caller, scope, [PeopleRoles.Admin], "set continue_as_new_events") is { } notAdmin)
                    return notAdmin;
                if (requested < ConfigurationReader.MinimumHandOverEvents)
                    return Error(400, $"continue_as_new_events must be at least {ConfigurationReader.MinimumHandOverEvents}");
                handOver = requested;
            }

            var (libraries, unreplaced) = Library.Library.Replace(await OpenLibrariesAsync(context.RequestAborted), services.Organisation.LibraryOverrides);
            if (unreplaced.Count > 0)
                return Error(400, string.Join("; ", unreplaced));
            // Checks 18 and 38 before the run exists (LOG 495): a missing or mistyped parameter, or too many repositories, is the caller's to fix.
            var bound = parameters.ToDictionary(p => p.Key, p => YamlWriter.Read(p.Value, $"params.{p.Key}"));
            var check = RunCore.CheckStart(new LibrarySet(libraries), LibraryReference.TryParse(template)!, new RunInfo("", repositories, bound, TrackerIssue: body.TrackerIssue));
            if (check.Problems.Count > 0)
                return Error(400, string.Join("; ", check.Problems));
            var trackerIssue = check.TrackerIssue;
            if (NotAKey(trackerIssue))
                return Error(400, keyRefusal);
            if (!body.AcceptUnprotected && await UnprotectedAsync(repositories, dryRun, context.RequestAborted) is { Count: > 0 } unprotected)
                return Error(409, string.Join("; ", unprotected));
            var lockRef = await WriteLockAsync(libraries, context.RequestAborted);
            var runId = RunId(Guid.NewGuid().ToByteArray());
            var start = new RunStart(runId, template, repositories, parameters, lockRef, dryRun, caller.Actor, HandOverEvents: handOver, ParentBranch: parentBranch,
                TrackerIssue: trackerIssue, AcceptedUnprotected: body.AcceptUnprotected ? repositories : null, ApprovePlans: body.ApprovePlans);
            return await LaunchAsync(start, DateTimeOffset.UtcNow, null, context.RequestAborted);
        }

        static string RunId(byte[] from) => "run-" + Convert.ToHexStringLower(from)[..12];

        /// <summary>
        /// Records a root run, its lock and what it is started with, for a restart, and starts its workflow. A start that fails
        /// is recorded as the run's failure and answered 503. <paramref name="restart"/> is recorded with it on the run it restarts,
        /// and again as refused when another request has restarted that run meanwhile.
        /// </summary>
        async Task<IResult> LaunchAsync(RunStart start, DateTimeOffset now, OverrideRecord? restart, CancellationToken ct)
        {
            var runId = start.RunId;
            var run = new RunRecord(runId, null, start.Template, "starting", start.Requester, start.Repositories, start.DryRun, now, null, RestartedFrom: start.RestartedFrom);
            var stored = (await Artifacts.PutAsync(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(start, Stored)), ct)).Unwrap().Id;
            (await Records.AppendAsync(new RecordBatch([run], Locks: [new LockRecord(runId, start.LockRef, now)], Overrides: restart is null ? null : [restart],
                Artifacts: [new ArtifactRecord(runId, "", 0, ArtifactNames.RunStart, ArtifactNames.RunStart, stored, null, false, now)]), ct)).Unwrap();
            try
            {
                await services.Client.StartWorkflowAsync(RunWorkflowNames.Workflow, [start],
                    new WorkflowOptions(runId, services.Installation.TaskQueue) { IdReusePolicy = WorkflowIdReusePolicy.RejectDuplicate });
            }
            catch (WorkflowAlreadyStartedException) when (restart is not null)
            {
                (await Records.AppendAsync(new RecordBatch(Overrides: [restart with { Result = "refused: already restarted" }]), CancellationToken.None)).Unwrap();
                return AlreadyRestarted(restart.RunId, runId);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Run {Run} could not be started", runId);
                // Dated as the starting record it replaces: if Temporal took the start and only its reply was lost, whatever the
                // run records itself is newer and wins.
                var failed = run with { Status = "failed", Detail = $"the run could not be started: {e.Message}" };
                var written = await Records.AppendAsync(new RecordBatch([failed]), CancellationToken.None);
                if (!written.Ok)
                    logger.LogError("Run {Run}: its failed start could not be recorded: {Reason}: {Message}", runId, written.Error!.Reason, written.Error.Message);
                return Error(503, $"run {runId} failed: {failed.Detail}");
            }

            return Results.Json(new StartRunResponse(runId), Json, statusCode: 201);
        }

        /// <summary>
        /// Check 24's warning for each repository whose default branch is unprotected, so the person is asked before the run
        /// exists. The run's own check decides: a repository that cannot be read here is left to it, and so is every one where
        /// the organisation requires protection, since there is nothing to accept.
        /// </summary>
        async Task<IReadOnlyList<string>> UnprotectedAsync(IReadOnlyList<string> repositories, bool dryRun, CancellationToken ct)
        {
            if (services.Organisation.Policy.RequireProtection || services.Providers.ForRun("code_host", dryRun) is not ICodeHostProvider host)
                return [];
            var d = new DiagnosticBag();
            foreach (var name in repositories)
            {
                var repo = new RepoRef(name);
                if (await host.GetDefaultBranchAsync(repo, ct) is { Ok: true, Value: { } branch }
                    && await host.GetBranchProtectionAsync(repo, branch, ct) is { Ok: true, Value: { } protection })
                    RunStartChecks.BranchProtection(name, branch, protection.Protected, required: false, acceptedBy: null, d);
            }

            return d.Select(x => x.Message).ToList();
        }

        /// <summary>The organisation's libraries, read now: a run starts on them as they are, not as the read routes cache them.</summary>
        async Task<IReadOnlyList<Library.Library>> OpenLibrariesAsync(CancellationToken ct)
        {
            var opened = new List<Library.Library>();
            foreach (var source in services.Organisation.Libraries)
            {
                var (library, problem) = await LibrarySources.OpenAsync(source, services.Organisation.Location, ct);
                opened.Add(library ?? throw new InvalidOperationException($"library {source.Name}: {problem}"));
            }

            return opened;
        }

        /// <summary>
        /// The run's lock (docs/08 sections 3 and 5.1): every content file of the organisation's libraries stored
        /// by content hash, and the lock that lists them, with the items replaced, stored as an artifact itself.
        /// </summary>
        async Task<string> WriteLockAsync(IReadOnlyList<Library.Library> libraries, CancellationToken ct)
        {
            var locked = new List<LockedLibrary>();
            foreach (var library in libraries)
            {
                foreach (var (_, text) in library.Files.All)
                    (await Artifacts.PutAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), ct)).Unwrap();
                locked.Add(LibraryLock.Pin(library));
            }

            var lockText = JsonSerializer.Serialize(new LibraryLock(locked,
                services.Organisation.LibraryOverrides.ToDictionary(o => o.Key.ToString(), o => o.Value.ToString())), Stored);
            return (await Artifacts.PutAsync(new MemoryStream(Encoding.UTF8.GetBytes(lockText)), ct)).Unwrap().Id;
        }

        /// <summary>
        /// The runs the caller may read: those where it is a viewer in the run's scope (docs/05 section 3.3), each with its pull
        /// requests; and for the root of an active tree (A1), the steps current across the tree's active runs the caller views,
        /// how many of them run, and how many of its waits need the caller, as <c>GET /attention</c> decides it.
        /// </summary>
        public async Task<IResult> ListAsync(HttpContext context, Caller caller)
        {
            var ct = context.RequestAborted;
            var all = (await Records.QueryAsync<RunRecord>(Queries.Runs, new Dictionary<string, string>(), ct)).Unwrap();
            bool Viewed(RunRecord r) => RolesIn(caller, ScopeOf(r)).Contains(PeopleRoles.Viewer);
            var visible = all.Where(Viewed).ToList();
            var roots = visible.Where(r => r.ParentRunId is null && Active(r)).ToList();
            var needing = roots.Count == 0 ? [] : await NeedingAsync(caller, ct);
            var children = all.Where(r => r.ParentRunId is not null).ToLookup(r => r.ParentRunId!, StringComparer.Ordinal);
            var activity = new Dictionary<string, (IReadOnlyList<CurrentStep> Current, int NeedsYou)>(StringComparer.Ordinal);
            foreach (var root in roots)
            {
                var members = Subtree(root, r => children[r.RunId]).Where(r => Active(r) && Viewed(r)).ToList();
                var ids = members.Select(r => r.RunId).ToHashSet(StringComparer.Ordinal);
                activity[root.RunId] = (await CurrentStepsAsync(members, ct), needing.Count(i => ids.Contains(i.Run.RunId)));
            }

            var rows = new List<RunSummary>();
            foreach (var r in visible)
            {
                var links = await PullRequestLinksAsync(r.RunId, ct);
                rows.Add(activity.TryGetValue(r.RunId, out var a)
                    ? SummaryOf(r, links, a.Current, a.NeedsYou, a.Current.Count(c => c.Status == "running"))
                    : SummaryOf(r, links));
            }

            return Results.Json(new RunList(rows), Json);
        }

        /// <summary>Whether a run is going: it may have current steps and waits that need someone.</summary>
        static bool Active(RunRecord r) => r.Status is "starting" or "running";

        /// <summary>The run and its descendants, depth first, each run before its children, children in the order started.</summary>
        static IEnumerable<RunRecord> Subtree(RunRecord run, Func<RunRecord, IEnumerable<RunRecord>> childrenOf)
        {
            yield return run;
            foreach (var child in childrenOf(run).OrderBy(c => c.StartedAt ?? c.UpdatedAt).ThenBy(c => c.RunId, StringComparer.Ordinal))
                foreach (var r in Subtree(child, childrenOf))
                    yield return r;
        }

        /// <summary>
        /// The steps current in the runs, in the order given: each step whose status, as the plan shows it, is <c>running</c>,
        /// <c>retrying</c> or a wait. A container step (<c>chain</c>, <c>parallel</c>, <c>for_each</c>) and a <c>run.child</c>
        /// step are not counted: the console's tree shows their branches and child runs in their place, not them.
        /// </summary>
        async Task<IReadOnlyList<CurrentStep>> CurrentStepsAsync(IEnumerable<RunRecord> runs, CancellationToken ct)
        {
            var current = new List<CurrentStep>();
            IReadOnlyList<ArtifactRecord>? revisions = null;
            var list = runs.ToList();
            foreach (var run in list)
            {
                var p = new Dictionary<string, string> { ["run_id"] = run.RunId };
                var timeline = (await Records.QueryAsync<TimelineRecord>(Queries.Timeline, new Dictionary<string, string>(p) { ["after"] = "0" }, ct)).Unwrap();
                var waits = (await Records.QueryAsync<WaitRecord>(Queries.Waits, new Dictionary<string, string>(p) { ["open"] = "true" }, ct)).Unwrap().Where(w => w.Kind != "");
                var steps = Statuses(timeline, waits).Where(s => s.Value is "running" or "retrying" || s.Value.StartsWith("waiting(", StringComparison.Ordinal)).ToList();
                if (steps.Count == 0)
                    continue;
                // The first run given is the root of the others, whose artifacts hold every descendant's plan revisions.
                revisions ??= await PlanRevisionsAsync(list[0].RunId, ct);
                var plan = (await LoadPlanAsync(run, null, null, ct, revisions)).Plan?.Plan;
                current.AddRange(steps.Where(s => plan?.StepById(s.Key) is not ({ Container: not null } or { Form: FeatureFlow.Model.Plans.StepForm.Action, Action: "run.child" }))
                    .Select(s => new CurrentStep(run.RunId, s.Key, s.Value)));
            }

            return current;
        }

        /// <summary>A run's pull requests as links, as the run last read them.</summary>
        async Task<IReadOnlyList<PullRequestLink>> PullRequestLinksAsync(string runId, CancellationToken ct) =>
            (await Records.QueryAsync<PullRequestRecord>(Queries.PullRequests, new Dictionary<string, string> { ["run_id"] = runId }, ct)).Unwrap()
            .Select(PullRequestLinkOf).ToList();

        /// <summary>The run, if the caller is a viewer in its scope; null otherwise, so every read of a run refuses alike (404).</summary>
        async Task<RunRecord?> VisibleRunAsync(Caller caller, string id, CancellationToken ct)
        {
            var run = (await Records.QueryAsync<RunRecord>(Queries.Run, new Dictionary<string, string> { ["run_id"] = id }, ct)).Unwrap().FirstOrDefault();
            return run is not null && RolesIn(caller, ScopeOf(run)).Contains(PeopleRoles.Viewer) ? run : null;
        }

        /// <summary>
        /// The run's page (LOG 396): the run; every wait, open first, then closed ones most recently closed first, each with
        /// whether the caller may answer it now (<see cref="CheckAnswer"/>), who has answered while more must
        /// (<c>min_count</c>), and the answer that closed it; the timeline after <paramref name="after"/>; the children; every
        /// answer and override recorded; the override keys the caller may use on it; its pull requests as last read; its inputs
        /// (the parameters of its latest plan revision); and the steps current in it and its active descendants (A1, A5).
        /// </summary>
        public async Task<IResult> ShowAsync(HttpContext context, Caller caller, string id, string? after)
        {
            var ct = context.RequestAborted;
            var p = new Dictionary<string, string> { ["run_id"] = id };
            var run = (await Records.QueryAsync<RunRecord>(Queries.Run, p, ct)).Unwrap().FirstOrDefault();
            if (run is null || !RolesIn(caller, ScopeOf(run)).Contains(PeopleRoles.Viewer))
                return Error(404, $"no run {id}");
            // A wait closed before any record of its opening was written has no kind (LOG 374): there is nothing to show of it.
            var waits = (await Records.QueryAsync<WaitRecord>(Queries.Waits, p, ct)).Unwrap().Where(w => w.Kind != "")
                .OrderByDescending(w => w.Open).ThenByDescending(w => w.Open ? DateTimeOffset.MinValue : w.UpdatedAt).ToList();
            var timeline = (await Records.QueryAsync<TimelineRecord>(Queries.Timeline, new Dictionary<string, string>(p) { ["after"] = after ?? "0" }, ct)).Unwrap();
            var children = (await Records.QueryAsync<RunRecord>(Queries.Runs, new Dictionary<string, string> { ["parent_run_id"] = id }, ct)).Unwrap();
            var answers = (await Records.QueryAsync<AnswerRecord>(Queries.Answers, p, ct)).Unwrap();
            var overrides = (await Records.QueryAsync<OverrideRecord>(Queries.Overrides, p, ct)).Unwrap();
            var views = await WaitViewsAsync(caller, run, waits, answers, ct);
            var pullRequests = (await Records.QueryAsync<PullRequestRecord>(Queries.PullRequests, p, ct)).Unwrap();
            var latest = (await PlanRevisionsAsync(id, ct)).Where(a => a.RunId == id).MaxBy(a => a.Execution);
            var inputs = latest is null ? null : PlanSource.Read(await ReadTextAsync(latest.Ref, ct)).Parameters;
            var subtree = new List<RunRecord>();
            async Task CollectAsync(RunRecord r, IReadOnlyList<RunRecord>? kids)
            {
                if (!Active(r) || !RolesIn(caller, ScopeOf(r)).Contains(PeopleRoles.Viewer))
                    return;
                subtree.Add(r);
                kids ??= (await Records.QueryAsync<RunRecord>(Queries.Runs, new Dictionary<string, string> { ["parent_run_id"] = r.RunId }, ct)).Unwrap();
                foreach (var child in kids.OrderBy(c => c.StartedAt ?? c.UpdatedAt).ThenBy(c => c.RunId, StringComparer.Ordinal))
                    await CollectAsync(child, null);
            }

            await CollectAsync(run, children);

            return Results.Json(new RunDetail(ViewOf(run, pullRequests.Select(PullRequestLinkOf).ToList()) with { RestartedAs = RestartedAs(overrides) }, views, timeline.Select(EntryOf).ToList(),
                children.Select(SummaryOf).ToList(), answers.Select(AnswerViewOf).ToList(), overrides.Select(OverrideViewOf).ToList(),
                OverridesAllowed(caller, ScopeOf(run)), pullRequests.Select(PullRequestViewOf).ToList(), inputs, await CurrentStepsAsync(subtree, ct),
                Active(run) ? (services.Providers.ForRun("sandbox", run.DryRun) as ISandboxProvider)?.NetworkAccess : null), Json);
        }

        /// <summary>
        /// The run-time override keys the caller may use in the scope, variants included, as <c>POST /runs/{id}/overrides</c> and
        /// <c>POST /runs/{id}/abort</c> would authorise them. Answering and recovering are not listed: a wait's <c>can_answer</c>
        /// says whether the caller may (LOG 417). <c>merge_anyway</c> is, since <c>can_answer</c> does not tell a decision's choices apart;
        /// and so is <c>grant_role</c> for an administrator (<c>POST /runs/{id}/grants</c>), which no configuration gives to another role.
        /// </summary>
        IReadOnlyList<string> OverridesAllowed(Caller caller, RoleScope scope)
        {
            if (caller.Actor == PeopleRoles.PolicyActor)
                return [];
            var roles = RolesIn(caller, scope);
            return Overrides.DefaultRoles.Keys.Where(k => k is not (Overrides.Answer or Overrides.AnswerQuestion or Overrides.Recover) && RolesForKey(k).Intersect(roles).Any())
                .Concat(roles.Contains(PeopleRoles.Admin) ? [GrantRole] : []).ToList();
        }
    }

    // Store records are not responses: each is mapped to the view the API answers with (docs/02 section 7).

    static RunSummary SummaryOf(RunRecord r) => SummaryOf(r, null);

    /// <summary>A run in a list, with its pull requests and, for the root of an active tree, the tree's current steps, waits needing the caller and running steps.</summary>
    static RunSummary SummaryOf(RunRecord r, IReadOnlyList<PullRequestLink>? pullRequests, IReadOnlyList<CurrentStep>? current = null, int needsYou = 0, int running = 0) =>
        new(r.RunId, r.ParentRunId, r.Template, r.Status, r.Requester, r.Repositories, r.DryRun, r.UpdatedAt,
            r.Level, r.ParentStepId, TrackerIssueOf(r), r.TrackerTitle, r.StartedAt, pullRequests, current, needsYou, running);

    static RunView ViewOf(RunRecord r) => ViewOf(r, null);

    static RunView ViewOf(RunRecord r, IReadOnlyList<PullRequestLink>? pullRequests) =>
        new(r.RunId, r.ParentRunId, r.Template, r.Status, r.Requester, r.Repositories, r.DryRun, r.UpdatedAt, r.Detail,
            r.Level, r.ParentStepId, TrackerIssueOf(r), r.TrackerTitle, r.StartedAt, pullRequests, r.RestartedFrom);

    /// <summary>The run's tracker issue, with its title and link where they were read; null for a run started for none.</summary>
    static TrackerIssueView? TrackerIssueOf(RunRecord r) => r.TrackerIssue is { } key ? new TrackerIssueView(key, r.TrackerTitle, r.TrackerUrl) : null;

    static TimelineEntry EntryOf(TimelineRecord t) => new(t.Sequence, t.Kind, t.StepId, t.Detail, t.At);

    /// <summary>The answer a person gave, as recorded (JSON <see cref="AnswerArgs"/>), or null for text that is not one (an abort's reason).</summary>
    static AnswerArgs? ArgsOf(string recorded)
    {
        try
        {
            return JsonSerializer.Deserialize<AnswerArgs>(recorded, Stored);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>What an answer chose: its outcome, else its action (an intervention's recovery, a patch approval's).</summary>
    static string ChoiceOf(AnswerArgs args) => args.Outcome ?? args.Action ?? "";

    /// <summary>Whether a recorded result is the run's reply to a delivered answer, not <c>sent</c>, <c>pending: ...</c> or <c>refused: ...</c>.</summary>
    static bool Delivered(string result) =>
        result != "sent" && !result.StartsWith(Pending, StringComparison.Ordinal) && !result.StartsWith("refused: ", StringComparison.Ordinal);

    /// <summary>An answer record as history shows it; an abort's text is its reason.</summary>
    static AnswerView AnswerViewOf(AnswerRecord a) =>
        a.WaitId == "abort" ? new AnswerView(a.WaitId, a.Actor, "abort", a.Reason ?? a.Answer, a.Result, a.At)
        : ArgsOf(a.Answer) is { } args ? new AnswerView(a.WaitId, a.Actor, ChoiceOf(args), a.Reason ?? args.Reason, a.Result, a.At)
        : new AnswerView(a.WaitId, a.Actor, "", a.Reason, a.Result, a.At);

    static OverrideView OverrideViewOf(OverrideRecord o) => new(o.OverrideId, o.Key, o.Actor, o.Reason, o.StepId, o.Change, o.Result, o.At);
}
