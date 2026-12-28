using System.Text.Json.Nodes;
using FeatureFlow.Hosting;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Testing;
using Temporalio.Api.Enums.V1;

namespace FeatureFlow.Integration.Tests;

/// <summary>
/// F2 (docs/12 A1; LOG 331, 341): std's <c>ticket_delivery</c> on the memory providers, with its default
/// <c>engine_can_merge: false</c> and an organisation rule requiring a person's approval on <c>*.merge_action</c>. The merge
/// step opens <c>ticket.merge_action</c>; approved, the engine merges, into the default branch too. A person who merges on the code host before
/// the answer is accepted: the decision closes as answered there, the timeline names who merged, and no intervention is raised.
/// </summary>
[Trait("Category", "Integration")]
public class MergeActionDecisionTests
{
    const string Policy = "    - { match: \"*.merge_action\", roles: [approver], auto: false }";

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Starts a ticket and returns its run and the merge_action decision it opens, checking that decision's record.</summary>
    static async Task<(string Id, string Wait)> AtMergeDecisionAsync(Harness h, InMemoryForge forge, RepoRef repo, string ticket)
    {
        var id = h.Start("std:templates/ticket_delivery", "--param", $"ticket_id={ticket}", "--repo", "acme/api");
        var waitId = await h.WaitForWaitAsync(id, TimeSpan.FromMinutes(3));
        var wait = (await h.ShowAsync(id))["waits"]!.AsArray().Single(w => w!["wait_id"]!.ToString() == waitId)!;
        Assert.Equal(("gate", "deliver.merge", "ticket.merge_action"), (wait["kind"]!.ToString(), wait["step_id"]!.ToString(), wait["decision_type"]!.ToString()));
        Assert.Equal(["approve", "reject"], wait["choices"]!.AsArray().Select(c => c!.ToString()));
        Assert.Equal(PullRequestStates.Open, (await new InMemoryCodeHost(forge).GetPullRequestAsync(new PullRequestRef(repo, 1), Ct)).Unwrap().State);
        return (id, waitId!);
    }

    /// <summary>A pull request event wakes the merge step's watch, so it reads again now rather than at its next poll.</summary>
    static Task WakeAsync(Harness h, string id) =>
        h.Client.GetWorkflowHandle(id).SignalAsync(RunWorkflowNames.Wake, [new WakeSignal("test", "pull_request.closed")]);

    [Fact]
    public async Task The_merge_action_decision_once_approved_makes_the_engine_merge_and_completes_the_run()
    {
        var (h, forge, repo) = await ForgeTicketTests.StartAsync("merge-action", policy: Policy);
        await using var _ = h;
        var (id, wait) = await AtMergeDecisionAsync(h, forge, repo, "T-1");

        Assert.Equal(0, h.Cli("answer", id, wait, "approve").Exit);
        var (exit, end, error) = h.Cli("wait", id, "--timeout", "120");

        var view = await h.ShowAsync(id);
        Assert.True(exit == 0, end + error + view.ToJsonString());
        Assert.Equal($"run {id} completed", end.Trim());
        var timeline = Timeline(view);
        Assert.Contains(timeline, t => t.Kind == "answered" && t.StepId == wait && t.Detail == "approve by tester: the integration test");
        Assert.Contains(timeline, t => t.Kind == "agent" && t.Detail.StartsWith("merged ", StringComparison.Ordinal) && t.Detail.Contains("by feature-flow, approved by tester", StringComparison.Ordinal));
        Assert.DoesNotContain(timeline, t => t.Detail.Contains("not through Feature Flow", StringComparison.Ordinal) || t.Detail.Contains("not given through Feature Flow", StringComparison.Ordinal));
        // A ticket is squashed, so the engine closes its pull request with a link to the commit now on main.
        Assert.Contains($"Squashed into main as {forge.Resolve(repo, "main")}", forge.Comments(new PullRequestRef(repo, 1)).Single(c => c.StartsWith("Squashed", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Empty(await h.WorkflowTaskFailuresAsync(id));
    }

    [Fact]
    public async Task A_merge_whose_checks_a_person_skipped_lists_them_and_merging_anyway_completes_the_run()
    {
        var (h, forge, repo) = await ForgeTicketTests.StartAsync("merge-anyway", policy: Policy);
        await using var _ = h;
        var id = h.Start("std:templates/ticket_delivery", "--param", "ticket_id=T-6", "--repo", "acme/api");
        var (skipped, _, refusal) = h.Cli("override", id, "skip", "--step", "deliver.checks", "--reason", "CI is down", "--change", "outcome=passed");
        Assert.True(skipped == 0, refusal);
        var waitId = (await h.WaitForWaitAsync(id, TimeSpan.FromMinutes(3)))!;
        var wait = (await h.ShowAsync(id))["waits"]!.AsArray().Single(w => w!["wait_id"]!.ToString() == waitId)!;
        Assert.Equal(["check_again", "merge_anyway", "reject"], wait["choices"]!.AsArray().Select(c => c!.ToString()));
        Assert.Contains("Missing: require_checks: no passing ci.checks result for acme/api", wait["prompt"]!.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("require_tested", wait["prompt"]!.ToString(), StringComparison.Ordinal);

        Assert.Equal(0, h.Cli("answer", id, waitId, "merge_anyway").Exit);
        var (exit, end, error) = h.Cli("wait", id, "--timeout", "120");

        var view = await h.ShowAsync(id);
        Assert.True(exit == 0, end + error + view.ToJsonString());
        var timeline = Timeline(view);
        Assert.Contains(timeline, t => t.Kind == "answered" && t.StepId == waitId && t.Detail == "merge_anyway by tester: the integration test");
        Assert.Contains(timeline, t => t.Kind == "agent" && t.Detail.Contains("approved by tester) without evidence: require_checks", StringComparison.Ordinal));
        Assert.Contains($"Squashed into main as {forge.Resolve(repo, "main")}", forge.Comments(new PullRequestRef(repo, 1)).Single(c => c.StartsWith("Squashed", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Empty(await h.WorkflowTaskFailuresAsync(id));
    }

    [Fact]
    public async Task A_merge_on_the_code_host_before_the_answer_closes_the_decision_records_who_merged_and_the_run_continues()
    {
        var (h, forge, repo) = await ForgeTicketTests.StartAsync("merge-bypass", policy: Policy);
        await using var _ = h;
        var (id, wait) = await AtMergeDecisionAsync(h, forge, repo, "T-2");

        forge.MergePullRequest(new PullRequestRef(repo, 1), "bob");
        await WakeAsync(h, id);
        var (exit, end, error) = h.Cli("wait", id, "--timeout", "120");

        var view = await h.ShowAsync(id);
        Assert.True(exit == 0, end + error + view.ToJsonString());
        Assert.Equal($"run {id} completed", end.Trim());
        Assert.Empty(view["waits"]!.AsArray());
        var timeline = Timeline(view);
        Assert.Contains(timeline, t => t.Detail == "bob merged acme/api#1 on the code host before ticket.merge_action was answered: the decision was not given through Feature Flow");
        Assert.Contains(timeline, t => t.Kind == "answered" && t.StepId == wait && t.Detail.StartsWith("on the code host, not through Feature Flow", StringComparison.Ordinal));
        Assert.DoesNotContain(timeline, t => t.Kind == "escalated");
        // The decision is closed: answering it now is refused.
        Assert.NotEqual(0, h.Cli("answer", id, wait, "approve").Exit);
        Assert.Empty(await h.WorkflowTaskFailuresAsync(id));
    }

    [Fact]
    public async Task An_approval_while_the_watch_reads_the_pull_request_lets_the_same_execution_merge()
    {
        // The CI race (LOG 492): the watch's read is in progress when the approval cancels it, and its "not yet" ends that
        // attempt after the cancel was asked. That result is the cancelled watch's, not the restarted execution's.
        var (h, forge, repo) = await ForgeTicketTests.StartAsync("merge-action-race", policy: Policy);
        await using var _ = h;
        var (id, wait) = await AtMergeDecisionAsync(h, forge, repo, "T-3");

        await ApproveWhileTheWatchReadsAsync(h, forge, id, wait);
        forge.ReleaseReads();
        await AssertMergedThroughFeatureFlowAsync(h, id, "feature-flow");
    }

    [Fact]
    public async Task A_read_that_finds_the_merge_after_the_approval_cancelled_it_does_not_speak_for_the_step()
    {
        // LOG 492: the person merges while the cancelled watch's read is held, so that read completes and reports the merge
        // as made before the decision was answered. Only the restarted execution speaks for the step: it reads the same
        // merge after the approval, and nothing says the decision was bypassed.
        var (h, forge, repo) = await ForgeTicketTests.StartAsync("merge-action-read-race", policy: Policy);
        await using var _ = h;
        var (id, wait) = await AtMergeDecisionAsync(h, forge, repo, "T-4");
        var handle = h.Client.GetWorkflowHandle(id);

        await ApproveWhileTheWatchReadsAsync(h, forge, id, wait);
        forge.MergePullRequest(new PullRequestRef(repo, 1), "alice");
        var watch = (await handle.FetchHistoryAsync()).Events.Last(e => e.EventType == EventType.ActivityTaskCancelRequested).ActivityTaskCancelRequestedEventAttributes.ScheduledEventId;
        forge.ReleaseRead();
        var ended = await UntilAsync(async () => (await handle.FetchHistoryAsync()).Events.FirstOrDefault(e =>
            (e.ActivityTaskCompletedEventAttributes?.ScheduledEventId ?? e.ActivityTaskCanceledEventAttributes?.ScheduledEventId ?? e.ActivityTaskFailedEventAttributes?.ScheduledEventId) == watch));
        // The cancelled watch's read completed: it found the merge, and reported it as the step's outcome.
        Assert.Equal(EventType.ActivityTaskCompleted, ended.EventType);
        forge.ReleaseReads();
        await AssertMergedThroughFeatureFlowAsync(h, id, "alice");
    }

    [Fact]
    public async Task A_wake_that_cancelled_the_watch_before_the_approval_did_does_not_outlive_it()
    {
        // LOG 492: a wake cancels the watch while its read is held, and the approval cancels it again before that cancel
        // lands. The approval's cancel ends the wake's claim on the step, so a later wake still wakes the restarted watch. The
        // code host refuses the approved merge, as branch protection does: the decision opens again with the reason, and a
        // person's merge there completes the run.
        var (h, forge, repo) = await ForgeTicketTests.StartAsync("merge-action-wake-race", policy: Policy);
        await using var _ = h;
        var (id, wait) = await AtMergeDecisionAsync(h, forge, repo, "T-5");
        var handle = h.Client.GetWorkflowHandle(id);
        forge.Fail("vcs.Merge", new ProviderError("rejected", "Changes must be made through a pull request."));

        await WatchReadingAsync(h, forge, id);
        var cancels = (await handle.FetchHistoryAsync()).Events.Count(e => e.EventType == EventType.ActivityTaskCancelRequested);
        await WakeAsync(h, id);
        await UntilAsync(async () => (await handle.FetchHistoryAsync()).Events.Count(e => e.EventType == EventType.ActivityTaskCancelRequested) > cancels ? (object)true : null);
        Assert.Equal(0, h.Cli("answer", id, wait, "approve").Exit);
        // The restarted watch's read is held behind the cancelled one's.
        await UntilAsync(() => Task.FromResult(forge.HeldReads > 1 ? (object)true : null));
        forge.ReleaseReads();
        var again = await UntilAsync(async () => (await h.ShowAsync(id))["waits"]!.AsArray().FirstOrDefault(w => w!["wait_id"]!.ToString() != wait));
        Assert.Equal("ticket.merge_action", again["decision_type"]!.ToString());
        Assert.Contains("rejected: Changes must be made through a pull request.", again["prompt"]!.ToString(), StringComparison.Ordinal);

        // Woken, the watch reads the merge now, well within its 30-second poll interval.
        forge.MergePullRequest(new PullRequestRef(repo, 1), "alice");
        await WakeAsync(h, id);
        Assert.Equal(0, h.Cli("wait", id, "--timeout", "15").Exit);
        var timeline = Timeline(await h.ShowAsync(id));
        Assert.Equal(2, timeline.Count(t => t.Kind == "decision_opened" && t.StepId == "deliver.merge"));
        Assert.Contains(timeline, t => t.Kind == "agent" && t.Detail.StartsWith("merged ", StringComparison.Ordinal) && t.Detail.Contains("by alice", StringComparison.Ordinal));
        Assert.DoesNotContain(timeline, t => t.Kind == "escalated");
        Assert.Empty(await h.WorkflowTaskFailuresAsync(id));
        // A1 follow-up 3: the merge_action gate's path: opened by an action, approved, opened again after a refusal, then closed by a merge on the code host.
        await h.RecordHistoryAsync(id, "merge_action");
    }

    /// <summary>
    /// Once the watch's first read has found the pull request open, a wake makes it read again now; that read is held.
    /// </summary>
    static async Task WatchReadingAsync(Harness h, InMemoryForge forge, string id)
    {
        await UntilAsync(async () => (await h.Client.WorkflowService.DescribeWorkflowExecutionAsync(new Temporalio.Api.WorkflowService.V1.DescribeWorkflowExecutionRequest
            {
                Namespace = h.Client.Options.Namespace,
                Execution = new Temporalio.Api.Common.V1.WorkflowExecution { WorkflowId = id },
            })).PendingActivities
            .Any(a => a.ActivityType.Name == "RunAction" && a.LastFailure?.Message.StartsWith("waiting", StringComparison.Ordinal) == true) ? (object)true : null);
        forge.HoldReads(InMemoryForge.PullRequestReads);
        await WakeAsync(h, id);
        await UntilAsync(() => Task.FromResult(forge.HeldReads > 0 ? (object)true : null));
    }

    /// <summary>While the watch's read is held, the decision is approved; returns once the approval's cancel of the watch is in the history.</summary>
    static async Task ApproveWhileTheWatchReadsAsync(Harness h, InMemoryForge forge, string id, string wait)
    {
        var handle = h.Client.GetWorkflowHandle(id);
        await WatchReadingAsync(h, forge, id);
        var cancels = (await handle.FetchHistoryAsync()).Events.Count(e => e.EventType == EventType.ActivityTaskCancelRequested);
        Assert.Equal(0, h.Cli("answer", id, wait, "approve").Exit);
        await UntilAsync(async () => (await handle.FetchHistoryAsync()).Events.Count(e => e.EventType == EventType.ActivityTaskCancelRequested) > cancels ? (object)true : null);
    }

    /// <summary>The run completes with one decision, answered through Feature Flow, and the merge recorded as made by <paramref name="by"/>, approved by the tester.</summary>
    static async Task AssertMergedThroughFeatureFlowAsync(Harness h, string id, string by)
    {
        var (exit, end, error) = h.Cli("wait", id, "--timeout", "120");

        var view = await h.ShowAsync(id);
        Assert.True(exit == 0, end + error + view.ToJsonString());
        var timeline = Timeline(view);
        Assert.Single(timeline, t => t.Kind == "decision_opened" && t.StepId == "deliver.merge");
        Assert.DoesNotContain(timeline, t => t.Kind == "attempt_failed");
        Assert.Contains(timeline, t => t.Kind == "agent" && t.Detail.StartsWith("merged ", StringComparison.Ordinal) && t.Detail.Contains($"by {by}, approved by tester", StringComparison.Ordinal));
        Assert.DoesNotContain(timeline, t => t.Detail.Contains("not through Feature Flow", StringComparison.Ordinal) || t.Detail.Contains("not given through Feature Flow", StringComparison.Ordinal));
        Assert.Empty(await h.WorkflowTaskFailuresAsync(id));
    }

    static async Task<T> UntilAsync<T>(Func<Task<T?>> read)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(1);
        while (DateTime.UtcNow < deadline)
        {
            if (await read() is { } value)
                return value;
            await Task.Delay(200, Ct);
        }

        throw new TimeoutException("the condition was not met within a minute");
    }

    static List<(string Kind, string StepId, string Detail)> Timeline(JsonNode view) =>
        view["timeline"]!.AsArray().Select(e => (e!["kind"]!.ToString(), e["step_id"]?.ToString() ?? "", e["detail"]?.ToString() ?? "")).ToList();
}
