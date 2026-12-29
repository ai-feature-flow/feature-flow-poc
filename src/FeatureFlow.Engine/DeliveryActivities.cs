using FeatureFlow.Engine.Actions;
using FeatureFlow.Interpreter;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;
using Temporalio.Activities;
using Temporalio.Exceptions;

namespace FeatureFlow.Engine;

/// <summary>A declarative tracker update to make (docs/03 section 2.5): the run's issue and the library status to move it to.</summary>
public sealed record TrackerCall(string Issue, string Status, string StepId, bool DryRun);

/// <summary>
/// A request against a run tree's work-item budget (F11): to create <see cref="Adding"/> descendant runs. With
/// <see cref="Child"/>, the one run about to be started, recorded as the reservation if the budget allows it.
/// </summary>
public sealed record WorkItemRequest(WorkItemBudget Budget, int Adding, RunRecord? Child = null);

/// <summary>
/// A parent run's work branch in each repository it gives a child (LOG 196): the child's parent branch. Created from the
/// parent's own parent branch, else the repository's default branch, where it does not exist yet.
/// </summary>
public sealed record WorkBranchesCall(IReadOnlyList<string> Repositories, string WorkBranch, string? ParentBranch, bool DryRun);

/// <summary>What <see cref="RunActivities.EnsureWorkBranchesAsync"/> did, for the timeline, or why it could not.</summary>
public sealed record WorkBranchesResult(IReadOnlyList<string> Events, string? Error);

/// <summary>The engine's activities for delivery: declarative tracker updates and the work-item budget.</summary>
public sealed partial class RunActivities
{
    /// <summary>
    /// Moves the run's tracker issue to a library status. A failed update never fails a step (docs/03 section 2.5): an
    /// infrastructure error is retried; a configuration fault, a status the tracker does not map or an issue it does not
    /// have comes back as a note for the run's timeline.
    /// </summary>
    [Activity]
    public async Task<string> UpdateTrackerAsync(TrackerCall call)
    {
        if (services.Providers.ForRun("tracker", call.DryRun) is not ITrackerProvider tracker)
            return $"no tracker is configured: {call.Issue} stays as it is (wanted {call.Status})";
        var result = await tracker.TransitionAsync(new IssueRef(call.Issue), call.Status, ActivityExecutionContext.Current.CancellationToken);
        if (result.Ok)
            return $"moved {call.Issue} to {call.Status}";
        var (kind, reason) = result.Error!.ForStep();
        if (kind is null)
            throw new ApplicationFailureException($"tracker: {reason}", errorType: "infrastructure");
        return $"could not move {call.Issue} to {call.Status}: {reason}";
    }

    /// <summary>
    /// Creates the run's work branch in each repository that lacks it, as the first step to touch a repository does
    /// (docs/04 section 2), so a child started with it as its parent branch finds it (LOG 196). An infrastructure error is
    /// retried; a missing parent branch or a configuration fault comes back as the reason the step stops for a person.
    /// </summary>
    [Activity]
    public async Task<WorkBranchesResult> EnsureWorkBranchesAsync(WorkBranchesCall call)
    {
        var ct = ActivityExecutionContext.Current.CancellationToken;
        if (services.Providers.ForRun("vcs", call.DryRun) is not IVcsProvider vcs || services.Providers.ForRun("code_host", call.DryRun) is not ICodeHostProvider host)
            return new WorkBranchesResult([], null);
        var events = new List<string>();
        try
        {
            foreach (var repository in call.Repositories)
            {
                var repo = new RepoRef(repository);
                var parent = "";
                var branch = EngineActions.Must(await vcs.EnsureBranchAsync(repo, call.WorkBranch, async () =>
                {
                    parent = call.ParentBranch ?? EngineActions.Must(await host.GetDefaultBranchAsync(repo, ct), $"could not read {repository}'s default branch");
                    return EngineActions.Must(await vcs.ResolveAsync(repo, "refs/heads/" + parent, ct), $"could not read {parent} in {repository}")
                           ?? throw ActionStop.CannotAnswer($"{repository} has no branch {parent} to start {call.WorkBranch} from");
                }, ct), $"could not create {call.WorkBranch} in {repository}");
                if (branch.Created)
                    events.Add($"created branch {call.WorkBranch} in {repository} at {Revisions.Short(branch.Head)} from {parent}, for a child run");
            }
        }
        catch (ActionStop stop)
        {
            return new WorkBranchesResult(events, stop.Message);
        }
        catch (ActionInfrastructureException e)
        {
            throw new ApplicationFailureException(e.Message, errorType: "infrastructure");
        }

        return new WorkBranchesResult(events, null);
    }

    /// <summary>
    /// The work-item budget (F11): counts the root's descendant runs in the record store (every run whose parent chain
    /// reaches the root, the child being asked for excepted, so a retry does not count it twice) and refuses when adding
    /// would pass the limit: the budget's, plus every <c>raise_work_items</c> override recorded on the root run.
    /// A child the budget allows is recorded at once, so the next request counts it. Returns why it is refused, or null.
    /// </summary>
    [Activity]
    public async Task<string?> ReserveWorkItemsAsync(WorkItemRequest request)
    {
        var ct = ActivityExecutionContext.Current.CancellationToken;
        var descendants = new HashSet<string>(StringComparer.Ordinal);
        var frontier = new Queue<string>([request.Budget.RootRunId]);
        while (frontier.TryDequeue(out var parent))
        {
            var children = await services.RecordStore.QueryAsync<RunRecord>(Queries.Runs, new Dictionary<string, string> { ["parent_run_id"] = parent }, ct);
            if (!children.Ok)
                throw new ApplicationFailureException($"the record store cannot list runs: {children.Error!.Message}", errorType: "infrastructure");
            foreach (var child in children.Value!.Where(c => descendants.Add(c.RunId)))
                frontier.Enqueue(child.RunId);
        }

        if (request.Child is { } reserved)
            descendants.Remove(reserved.RunId);
        var limit = request.Budget.Limit + await RaisedWorkItemsAsync(request.Budget.RootRunId, ct);
        if (descendants.Count + request.Adding > limit)
            return $"F11: the run tree of {request.Budget.RootRunId} may create {limit} descendant run(s) (budget.max_work_items within the "
                   + $"organisation's ceiling, and any raise); it has {descendants.Count}, and this would add {request.Adding}. An administrator may raise "
                   + $"the limit on {request.Budget.RootRunId} ({Overrides.RaiseWorkItems}); then retry";
        if (request.Child is { } record)
        {
            var written = await services.RecordStore.AppendAsync(new RecordBatch([record]), ct);
            if (!written.Ok)
                throw new ApplicationFailureException($"the record store cannot record the child run: {written.Error!.Message}", errorType: "infrastructure");
        }

        return null;
    }

    /// <summary>
    /// How much people have raised a root run's work-item limit. The API records an override as sent and again with the
    /// run's reply, under one id: it counts once, and not at all when the run refused it.
    /// </summary>
    async Task<long> RaisedWorkItemsAsync(string rootRunId, CancellationToken ct)
    {
        var overrides = await services.RecordStore.QueryAsync<OverrideRecord>(Queries.Overrides, new Dictionary<string, string> { ["run_id"] = rootRunId }, ct);
        if (!overrides.Ok)
            throw new ApplicationFailureException($"the record store cannot list overrides: {overrides.Error!.Message}", errorType: "infrastructure");
        return overrides.Value!.Where(o => o.Key == Overrides.RaiseWorkItems).GroupBy(o => o.OverrideId).Select(g => g.Last())
            .Where(o => !o.Result.StartsWith("refused: ", StringComparison.Ordinal)).Sum(o => (long)(WorkItems.More(o.Change) ?? 0));
    }
}
