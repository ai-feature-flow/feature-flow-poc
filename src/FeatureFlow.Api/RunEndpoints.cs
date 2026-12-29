using System.Security.Cryptography;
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
using static FeatureFlow.Api.ApiHttp;

namespace FeatureFlow.Api;

/// <summary>Runs: start, list, show and restart.</summary>
sealed class RunEndpoints(ApiServices services, ILogger logger, RunAccess access, PlanReading plans, Decisions decisions, WaitReading waitReading)
{
    public void Map(WebApplication app)
    {
        app.MapPost("/runs", (Delegate)((HttpContext c) => access.Guard(c, caller => StartAsync(c, caller))))
            .Taking<StartRunRequest>().Described<StartRunResponse>("startRun", 201, 400, 403, 409, 503);
        app.MapGet("/runs", (HttpContext c, int? page) => access.Guard(c, caller => ListAsync(c, caller, page ?? 1)))
            .Described<RunList>("listRuns", 200, 400);
        app.MapGet("/runs/{id}", (HttpContext c, string id, string? after) => access.Guard(c, caller => ShowAsync(c, caller, id, after)))
            .Described<RunDetail>("getRun", 200, 404);
        app.MapPost("/runs/{id}/restart", (HttpContext c, string id) => access.Guard(c, caller => RestartAsync(c, caller, id)))
            .Taking<RestartRunRequest>().Described<StartRunResponse>("restartRun", 201, 400, 403, 404, 409, 503);
    }

    /// <summary>A plain branch name: not a full reference, no spaces or Git's forbidden characters, no empty or dot-led parts.</summary>
    static bool ValidBranch(string name) =>
        name.Length is > 0 and <= 200 && !name.StartsWith("refs/", StringComparison.Ordinal) && !name.EndsWith('/')
            && !name.EndsWith(".lock", StringComparison.Ordinal)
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
        // Starting a run steers work in its repositories; a run is in at most one team's scope, so adding a repository
        // cannot pick a looser team.
        if (Approval.MoreThanOneTeam(services.Organisation, repositories) is { } teams)
            return Error(400, teams);
        var scope = access.ScopeOf(repositories);
        if (access.Refuse(caller, scope, [PeopleRoles.Steerer], "start a run") is { } refused)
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
        // The branch the run's work branch starts from and merges into; default the repository's default branch.
        var parentBranch = body.ParentBranch;
        if (parentBranch is not null && !ValidBranch(parentBranch))
            return Error(400, $"parent_branch must be a branch name, such as ff/epic/billing, not '{parentBranch}'");
        // The run's tracker issue (run.tracker_issue): its input, read from the tracker, and where declarative updates go.
        // A template that names its tracker parameter gives it from that parameter.
        static bool NotAKey(string? issue) => issue is not null && (issue.Length is 0 or > 200 || issue.Any(char.IsControl));
        const string keyRefusal = "tracker_issue must be a tracker key, such as ACME-12 or owner/repo#12";
        if (NotAKey(body.TrackerIssue))
            return Error(400, keyRefusal);
        var handOver = services.Installation.ContinueAsNewEvents;
        if (body.ContinueAsNewEvents is { } requested)
        {
            // A run's own hand-over threshold is an administrator's override, and never below the floor.
            if (access.Refuse(caller, scope, [PeopleRoles.Admin], "set continue_as_new_events") is { } notAdmin)
                return notAdmin;
            if (requested < ConfigurationReader.MinimumHandOverEvents)
                return Error(400, $"continue_as_new_events must be at least {ConfigurationReader.MinimumHandOverEvents}");
            handOver = requested;
        }

        var (libraries, unreplaced) = Library.Library.Replace(await OpenLibrariesAsync(context.RequestAborted), services.Organisation.LibraryOverrides);
        if (unreplaced.Count > 0)
            return Error(400, string.Join("; ", unreplaced));
        // Checked before the run exists: a missing or mistyped parameter, or too many repositories, is the caller's to
        // fix.
        var bound = parameters.ToDictionary(p => p.Key, p => YamlWriter.Read(p.Value, $"params.{p.Key}"));
        var check = RunCore.CheckStart(new LibrarySet(libraries), LibraryReference.TryParse(template)!,
            new RunInfo("", repositories, bound, TrackerIssue: body.TrackerIssue));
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
        var run = new RunRecord(runId, null, start.Template, "starting", start.Requester, start.Repositories, start.DryRun, now, null,
            RestartedFrom: start.RestartedFrom);
        var stored = (await services.Artifacts.PutAsync(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(start, Stored)), ct)).Unwrap().Id;
        (await services.Records.AppendAsync(new RecordBatch([run], Locks: [new LockRecord(runId, start.LockRef, now)],
            Overrides: restart is null ? null : [restart],
            Artifacts: [new ArtifactRecord(runId, "", 0, ArtifactNames.RunStart, ArtifactNames.RunStart, stored, null, false, now)]), ct)).Unwrap();
        try
        {
            await services.Client.StartWorkflowAsync(RunWorkflowNames.Workflow, [start],
                new WorkflowOptions(runId, services.Installation.TaskQueue) { IdReusePolicy = WorkflowIdReusePolicy.RejectDuplicate });
        }
        catch (WorkflowAlreadyStartedException) when (restart is not null)
        {
            (await services.Records.AppendAsync(new RecordBatch(Overrides:
                [restart with { Result = "refused: already restarted", State = DeliveryStates.Refused }]), CancellationToken.None)).Unwrap();
            return AlreadyRestarted(restart.RunId, runId);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Run {Run} could not be started", runId);
            // Dated as the starting record it replaces: if Temporal took the start and only its reply was lost, whatever the
            // run records itself is newer and wins.
            var failed = run with { Status = "failed", Detail = $"the run could not be started: {e.Message}" };
            var written = await services.Records.AppendAsync(new RecordBatch([failed]), CancellationToken.None);
            if (!written.Ok)
                logger.LogError("Run {Run}: its failed start could not be recorded: {Reason}: {Message}", runId, written.Error!.Reason, written.Error.Message);
            return Error(503, $"run {runId} failed: {failed.Detail}");
        }

        return Results.Json(new StartRunResponse(runId), Json, statusCode: 201);
    }

    /// <summary>
    /// A warning for each repository whose default branch is unprotected, so the person is asked before the run exists.
    /// The run's own check decides: a repository that cannot be read here is left to it, and so is every one where the
    /// organisation requires protection, since there is nothing to accept.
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
    /// The run's lock: every content file of the organisation's libraries stored by content hash, and the lock that
    /// lists them, with the items replaced, stored as an artifact itself.
    /// </summary>
    async Task<string> WriteLockAsync(IReadOnlyList<Library.Library> libraries, CancellationToken ct)
    {
        var locked = new List<LockedLibrary>();
        foreach (var library in libraries)
        {
            foreach (var (_, text) in library.Files.All)
                (await services.Artifacts.PutAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), ct)).Unwrap();
            locked.Add(LibraryLock.Pin(library));
        }

        var lockText = JsonSerializer.Serialize(new LibraryLock(locked,
            services.Organisation.LibraryOverrides.ToDictionary(o => o.Key.ToString(), o => o.Value.ToString())), Stored);
        return (await services.Artifacts.PutAsync(new MemoryStream(Encoding.UTF8.GetBytes(lockText)), ct)).Unwrap().Id;
    }

    /// <summary>How many finished run trees a page of the run list has.</summary>
    const int FinishedTreesPage = 50;

    /// <summary>
    /// A page of the runs the caller may read (<see cref="RunList"/>): those where it is a viewer in the run's scope,
    /// each with its pull requests; and for the root of an active tree, the steps current across the tree's active runs
    /// the caller views, how many of them run, and how many of its waits need the caller, as <c>GET /attention</c>
    /// decides it. Each kind of record is read once for all the runs, so the queries do not grow with them.
    /// </summary>
    public async Task<IResult> ListAsync(HttpContext context, Caller caller, int page)
    {
        if (page < 1)
            return Error(400, "page must be 1 or more");
        var ct = context.RequestAborted;
        // The active trees are read first, so one that ends between the two reads is in both, not in neither.
        var active = page == 1 ? (await services.Records.QueryAsync<RunRecord>(Queries.ActiveTrees, new Dictionary<string, string>(), ct)).Unwrap() : [];
        // One tree more than the page tells whether another page follows.
        var finished = (await services.Records.QueryAsync<RunRecord>(Queries.FinishedTrees, new Dictionary<string, string>
        {
            ["limit"] = $"{FinishedTreesPage + 1}",
            ["offset"] = $"{(page - 1L) * FinishedTreesPage}",
        }, ct)).Unwrap();
        var all = active.Concat(finished).DistinctBy(r => r.RunId, StringComparer.Ordinal).ToList();
        var children = all.Where(r => r.ParentRunId is not null).ToLookup(r => r.ParentRunId!, StringComparer.Ordinal);
        var next = finished.Where(r => r.ParentRunId is null).Skip(FinishedTreesPage).FirstOrDefault();
        var left = next is null ? [] : Subtree(next, r => children[r.RunId]).Select(r => r.RunId).ToHashSet(StringComparer.Ordinal);

        var visible = all.Where(r => !left.Contains(r.RunId) && access.RolesIn(caller, access.ScopeOf(r)).Contains(PeopleRoles.Viewer)).ToList();
        var viewed = visible.Select(r => r.RunId).ToHashSet(StringComparer.Ordinal);
        var trees = visible.Where(r => r.ParentRunId is null && RunAccess.Active(r))
            .ToDictionary(r => r.RunId, root => Subtree(root, r => children[r.RunId]).Where(r => RunAccess.Active(r) && viewed.Contains(r.RunId))
                .ToList(), StringComparer.Ordinal);
        var going = trees.Values.SelectMany(t => t).ToList();
        var lockOf = await LocksOfAsync(all, ct);
        var waits = await OfRunsAsync<WaitRecord>(Queries.Waits, going, w => w.RunId, ct, ("open", "true"));
        var current = (await CurrentStepsAsync(going, waits, lockOf, ct)).ToLookup(s => s.RunId, StringComparer.Ordinal);
        var needing = await NeedingAsync(caller, going, waits, lockOf, ct);
        var pullRequests = await OfRunsAsync<PullRequestRecord>(Queries.PullRequests, visible, p => p.RunId, ct);

        return Results.Json(new RunList(visible.Select(r =>
        {
            var links = pullRequests[r.RunId].Select(RecordViews.PullRequestLinkOf).ToList();
            if (!trees.TryGetValue(r.RunId, out var members))
                return RecordViews.SummaryOf(r, links);
            var steps = members.SelectMany(m => current[m.RunId]).ToList();
            return RecordViews.SummaryOf(r, links, steps, members.Sum(m => needing.GetValueOrDefault(m.RunId)), steps.Count(s => s.Status == "running"));
        }).ToList(), next is not null), Json);
    }

    /// <summary>The runs' records of one kind, read in one query (<c>run_ids</c>), by run.</summary>
    async Task<ILookup<string, T>> OfRunsAsync<T>(string query, IEnumerable<RunRecord> runs, Func<T, string> runOf, CancellationToken ct,
        params (string Key, string Value)[] others) =>
        (await services.Records.QueryAsync<T>(query, others.Append(("run_ids", Queries.Many(runs.Select(r => r.RunId))))
            .ToDictionary(p => p.Item1, p => p.Item2), ct)).Unwrap()
        .ToLookup(runOf, StringComparer.Ordinal);

    /// <summary>What <see cref="PlanReading.LockOfAsync"/> answers for each of the runs of whole trees, read in one query.</summary>
    async Task<Func<RunRecord, Task<string?>>> LocksOfAsync(IReadOnlyList<RunRecord> trees, CancellationToken ct)
    {
        var locks = await OfRunsAsync<LockRecord>(Queries.Lock, trees, l => l.RunId, ct);
        var byId = trees.ToDictionary(r => r.RunId, StringComparer.Ordinal);
        string? LockOf(RunRecord run) => locks[run.RunId].FirstOrDefault()?.LockRef
            ?? (run.ParentRunId is { } parent && byId.TryGetValue(parent, out var above) ? LockOf(above) : null);
        return run => Task.FromResult(LockOf(run));
    }

    /// <summary>How many of the runs' open waits need the caller, by run, for those with any (<see cref="WaitReading.NeedsCaller"/>).</summary>
    async Task<IReadOnlyDictionary<string, int>> NeedingAsync(Caller caller, IReadOnlyList<RunRecord> runs, ILookup<string, WaitRecord> waits,
        Func<RunRecord, Task<string?>> lockOf, CancellationToken ct)
    {
        var answers = await OfRunsAsync<AnswerRecord>(Queries.Answers, runs.Where(r => waits.Contains(r.RunId)), a => a.RunId, ct);
        var needing = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var run in runs)
            foreach (var wait in waits[run.RunId])
            {
                var (canAnswer, minCount) = await decisions.MayAnswerAsync(caller, run, wait, ct, lockOf);
                if (WaitReading.NeedsCaller(caller, canAnswer, minCount > 1 ? WaitReading.ProgressOf(wait, [.. answers[run.RunId]], minCount) : null))
                    needing[run.RunId] = needing.GetValueOrDefault(run.RunId) + 1;
            }

        return needing;
    }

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
    /// <paramref name="waits"/> are the runs' open waits, and <paramref name="lockOf"/> their locks where already read.
    /// </summary>
    async Task<IReadOnlyList<CurrentStep>> CurrentStepsAsync(IReadOnlyList<RunRecord> runs, ILookup<string, WaitRecord> waits,
        Func<RunRecord, Task<string?>>? lockOf, CancellationToken ct)
    {
        var current = new List<CurrentStep>();
        var timelines = await OfRunsAsync<TimelineRecord>(Queries.Timeline, runs, t => t.RunId, ct);
        var artifacts = await OfRunsAsync<ArtifactRecord>(Queries.Artifacts, runs, a => a.RunId, ct);
        foreach (var run in runs)
        {
            var steps = PlanReading.Statuses(timelines[run.RunId], waits[run.RunId].Where(w => w.Kind != ""))
                .Where(s => s.Value is "running" or "retrying" || s.Value.StartsWith("waiting(", StringComparison.Ordinal)).ToList();
            if (steps.Count == 0)
                continue;
            var plan = (await plans.LoadPlanAsync(run, null, null, ct, [.. artifacts[run.RunId]], lockOf)).Plan?.Plan;
            current.AddRange(steps.Where(s =>
                plan?.StepById(s.Key) is not ({ Container: not null } or { Form: FeatureFlow.Model.Plans.StepForm.Action, Action: "run.child" }))
                .Select(s => new CurrentStep(run.RunId, s.Key, s.Value)));
        }

        return current;
    }

    /// <summary>
    /// The run's page: the run; every wait, open first, then closed ones most recently closed first, each with whether
    /// the caller may answer it now (<see cref="Decisions.CheckAnswer"/>), who has answered while more must
    /// (<c>min_count</c>), and the answer that closed it; the timeline after <paramref name="after"/>; the children;
    /// every answer and override recorded; the override keys the caller may use on it; its pull requests as last read;
    /// its inputs (the parameters of its latest plan revision); and the steps current in it and its active descendants.
    /// </summary>
    public async Task<IResult> ShowAsync(HttpContext context, Caller caller, string id, string? after)
    {
        var ct = context.RequestAborted;
        var p = new Dictionary<string, string> { ["run_id"] = id };
        var run = (await services.Records.QueryAsync<RunRecord>(Queries.Run, p, ct)).Unwrap().FirstOrDefault();
        if (run is null || !access.RolesIn(caller, access.ScopeOf(run)).Contains(PeopleRoles.Viewer))
            return Error(404, $"no run {id}");
        // A wait closed before any record of its opening was written has no kind: there is nothing to show of it.
        var waits = (await services.Records.QueryAsync<WaitRecord>(Queries.Waits, p, ct)).Unwrap().Where(w => w.Kind != "")
            .OrderByDescending(w => w.Open).ThenByDescending(w => w.Open ? DateTimeOffset.MinValue : w.UpdatedAt).ToList();
        var timeline = (await services.Records.QueryAsync<TimelineRecord>(Queries.Timeline,
            new Dictionary<string, string>(p) { ["after"] = after ?? "0" }, ct)).Unwrap();
        var children = (await services.Records.QueryAsync<RunRecord>(Queries.Runs, new Dictionary<string, string> { ["parent_run_id"] = id }, ct)).Unwrap();
        var answers = (await services.Records.QueryAsync<AnswerRecord>(Queries.Answers, p, ct)).Unwrap();
        var overrides = (await services.Records.QueryAsync<OverrideRecord>(Queries.Overrides, p, ct)).Unwrap();
        var views = await waitReading.WaitViewsAsync(caller, run, waits, answers, ct);
        var pullRequests = (await services.Records.QueryAsync<PullRequestRecord>(Queries.PullRequests, p, ct)).Unwrap();
        var latest = (await plans.PlanRevisionsAsync(id, ct)).Where(a => a.RunId == id).MaxBy(a => a.Execution);
        var inputs = latest is null ? null : PlanSource.Read(await plans.ReadTextAsync(latest.Ref, ct)).Parameters;
        var subtree = new List<RunRecord>();
        async Task CollectAsync(RunRecord r, IReadOnlyList<RunRecord>? kids)
        {
            if (!RunAccess.Active(r) || !access.RolesIn(caller, access.ScopeOf(r)).Contains(PeopleRoles.Viewer))
                return;
            subtree.Add(r);
            kids ??= (await services.Records.QueryAsync<RunRecord>(Queries.Runs, new Dictionary<string, string> { ["parent_run_id"] = r.RunId }, ct)).Unwrap();
            foreach (var child in kids.OrderBy(c => c.StartedAt ?? c.UpdatedAt).ThenBy(c => c.RunId, StringComparer.Ordinal))
                await CollectAsync(child, null);
        }

        await CollectAsync(run, children);
        var open = await OfRunsAsync<WaitRecord>(Queries.Waits, subtree, w => w.RunId, ct, ("open", "true"));

        return Results.Json(new RunDetail(
            RecordViews.ViewOf(run, pullRequests.Select(RecordViews.PullRequestLinkOf).ToList()) with { RestartedAs = RestartedAs(overrides) },
            views, timeline.Select(RecordViews.EntryOf).ToList(),
            children.Select(RecordViews.SummaryOf).ToList(), answers.Select(RecordViews.AnswerViewOf).ToList(),
            overrides.Select(RecordViews.OverrideViewOf).ToList(),
            OverridesAllowed(caller, access.ScopeOf(run)), pullRequests.Select(RecordViews.PullRequestViewOf).ToList(), inputs,
            await CurrentStepsAsync(subtree, open, lockOf: null, ct),
            RunAccess.Active(run) ? (services.Providers.ForRun("sandbox", run.DryRun) as ISandboxProvider)?.NetworkAccess : null), Json);
    }

    /// <summary>
    /// The run-time override keys the caller may use in the scope, variants included, as <c>POST /runs/{id}/overrides</c> and
    /// <c>POST /runs/{id}/abort</c> would authorise them. Answering and recovering are not listed: a wait's <c>can_answer</c>
    /// says whether the caller may. <c>merge_anyway</c> is, since <c>can_answer</c> does not tell a decision's choices
    /// apart; and so is <c>grant_role</c> for an administrator (<c>POST /runs/{id}/grants</c>), which no configuration
    /// gives to another role.
    /// </summary>
    IReadOnlyList<string> OverridesAllowed(Caller caller, RoleScope scope)
    {
        if (caller.Actor == PeopleRoles.PolicyActor)
            return [];
        var roles = access.RolesIn(caller, scope);
        return Overrides.DefaultRoles.Keys.Where(k => k is not (Overrides.Answer or Overrides.AnswerQuestion or Overrides.Recover)
            && access.RolesForKey(k).Intersect(roles).Any())
            .Concat(roles.Contains(PeopleRoles.Admin) ? [RunAccess.GrantRole] : []).ToList();
    }

    /// <summary>The run that restarts a run, as its restart was recorded on it; null when none does.</summary>
    static string? RestartedAs(IEnumerable<OverrideRecord> overrides) =>
        overrides.LastOrDefault(o => o.Key == Overrides.Restart)?.Change.GetValueOrDefault("run_id");

    /// <summary>
    /// Restarting an ended run: a new run linked to it, with its template, parameters, library versions and work
    /// branch, that begins at a step of its plan, or at the first. 409 is only for what the caller may accept: a
    /// default branch without protection, as for a start, and protected steps left unrun; every other refusal is 400.
    /// </summary>
    public async Task<IResult> RestartAsync(HttpContext context, Caller caller, string id)
    {
        var ct = context.RequestAborted;
        var (body, malformed) = await BodyAsync<RestartRunRequest>(context);
        if (body is null)
            return malformed!;
        if (Decisions.ReasonRefused(body.Reason, required: false) is { } refusedReason)
            return refusedReason;
        if (await access.VisibleRunAsync(caller, id, ct) is not { } run)
            return Error(404, $"no run {id}");
        if (access.Refuse(caller, access.ScopeOf(run), access.RolesForKey(Overrides.Restart), "restart a run") is { } refused)
            return refused;
        if (access.RefuseSkips(caller, access.ScopeOf(run), body.Skips) is { } refusedSkips)
            return refusedSkips;
        if (run.ParentRunId is { } parent)
            return Error(400, $"run {id} was started by run {parent}: restart the run at the top of its tree, from the step that started this one");
        if (RunAccess.Active(run))
            return Error(400, $"run {id} has not ended");
        var p = new Dictionary<string, string> { ["run_id"] = id };
        if (RestartedAs((await services.Records.QueryAsync<OverrideRecord>(Queries.Overrides, p, ct)).Unwrap()) is { } later)
            return AlreadyRestarted(id, later);
        var kept = (await services.Records.QueryAsync<ArtifactRecord>(Queries.Artifacts, p, ct)).Unwrap().Where(a => a.RunId == id && a.StepId == "").ToList();
        if (kept.FirstOrDefault(a => a.Name == ArtifactNames.RunStart) is not { } first || await plans.LockOfAsync(run, ct) is not { } lockRef)
            return Error(400, $"run {id} was started before runs could be restarted");
        var was = JsonSerializer.Deserialize<RunStart>(await plans.ReadTextAsync(first.Ref, ct), Stored)!;

        // One run at a time goes on with a work branch, so a run's restart has one id: of two requests at once, Temporal starts
        // the first and refuses the second. A restart whose start failed is a run of its own, and is restarted as one.
        var runId = RunId(SHA256.HashData(Encoding.UTF8.GetBytes("restart " + id)));
        var reason = string.IsNullOrWhiteSpace(body.Reason) ? null : body.Reason;
        // A run that never reached its first step has no state of its own: it goes on from what it was itself to go on from, if anything.
        var at = kept.FirstOrDefault(a => a.Name == ArtifactNames.RunState) is { } state ? new RestartPoint(id, state.Ref, null, "", null) : was.Restart;
        if (at is null && body.StepId is not null)
            return Error(400, $"run {id} ended before its first step: re-run it from the start");
        if (at is not null)
        {
            at = at with { StepId = body.StepId, Actor = caller.Actor, Reason = reason, Skips = body.Skips };
            var (libraries, _) = await plans.LockedLibrariesAsync(lockRef, new DiagnosticBag(), ct);
            if (RunCore.Restart(libraries, LibraryReference.TryParse(was.Template)!,
                RunCore.ReadState(await plans.ReadTextAsync(at.StateRef, ct)), runId, at).Refusal is { } error)
                return Error(error.Confirm is null ? 400 : 409, $"run {id} cannot be restarted there: {error.Error}", error.Confirm);
        }

        if (!body.AcceptUnprotected && await UnprotectedAsync(was.Repositories, was.DryRun, ct) is { Count: > 0 } unprotected)
            return Error(409, string.Join("; ", unprotected));
        var start = was with
        {
            RunId = runId,
            LockRef = lockRef,
            Requester = caller.Actor,
            AcceptedUnprotected = body.AcceptUnprotected ? was.Repositories : null,
            RestartedFrom = id,
            WorkRunId = was.WorkRunId ?? id,
            Restart = at,
        };
        var change = new Dictionary<string, string> { ["run_id"] = runId };
        if (body.Skips is { Count: > 0 } skips)
            change["skips"] = string.Join(", ", skips);
        // Dated as the ended run: a second request's record then never replaces one the started run has written.
        return await LaunchAsync(start, run.UpdatedAt, new OverrideRecord(id, "override-" + Guid.NewGuid().ToString("N")[..12], Overrides.Restart,
            caller.Actor, reason, body.StepId, change, "restarted", DateTimeOffset.UtcNow, DeliveryStates.Delivered), ct);
    }

    static IResult AlreadyRestarted(string id, string later) => Error(400, $"run {id} was already restarted, as {later}: restart that run");
}
