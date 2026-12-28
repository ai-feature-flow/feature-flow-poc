using System.Text.Json;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model;

namespace FeatureFlow.Interpreter.Tests;

/// <summary>
/// The decision an engine action raises (docs/04 section 4.5; LOG 331, 341): <c>scm.merge</c>'s <c>&lt;level&gt;.merge_action</c>,
/// a decision-kind wait on the running step. The step keeps watching while it is open; approve restarts the same execution
/// to merge, reject ends it <c>declined</c>, and a merge on the code host first closes it as answered there.
/// </summary>
public class ActionDecisionTests
{
    const string Merging = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: merging, level: ticket }
        defaults:
          routes:
            by_class: { failure: { escalate: true }, blocked: { escalate: true } }
        steps:
          - id: merge
            action: scm.merge
            with: { engine_can_merge: false }
            routes:
              merged: { end: completed }
              declined: { end: rejected }
              base_moved: merge
              checks_failed: { end: failed }
        """;

    static readonly Probe Lib = new("action-decision", ("merging", Merging));

    /// <summary>Starts the run, and the merge step asks for its decision.</summary>
    static RunCore AtDecision()
    {
        var core = Lib.Start("merging");
        Assert.Equal([new StartStep("merge", 1)], core.Advance());
        Assert.True(core.Apply(new ActionDecisionRequested("merge", "may acme/api#1 be merged into main?")).Accepted);
        return core;
    }

    [Fact]
    public void The_merge_step_opens_a_merge_action_decision_and_keeps_watching_at_the_same_execution()
    {
        var core = AtDecision();

        var wait = Assert.Single(core.State.Waits);
        Assert.Equal((WaitKind.Gate, "merge"), (wait.Kind, wait.StepId));
        Assert.Equal("ticket.merge_action", core.ActionDecisionTypeOf("merge"));
        Assert.Equal("open", core.ActionDecisionState("merge"));
        // The watch starts again at once, with the same execution: the decision does not hold the step, and no attempt is used.
        Assert.Equal([new StartStep("merge", 1)], core.Advance());
        Assert.Equal((1, 0), (core.State.Steps["merge"].Executions, core.State.Steps["merge"].AttemptsUsed));
        Assert.Contains(core.State.Trace, t => t is { Kind: "decision_opened", StepId: "merge" });
        // One is open at a time.
        Assert.False(core.Apply(new ActionDecisionRequested("merge", "again")).Accepted);
    }

    [Fact]
    public void Approving_restarts_the_step_at_the_same_execution_which_now_merges()
    {
        var core = AtDecision();
        core.Advance();

        Assert.Equal("merge: 'merged' is not an answer to its decision (approve, reject)", core.Check(new DecisionAnswered("merge", "merged")));
        Assert.True(core.Apply(new DecisionAnswered("merge", ActionDecisions.Approve)).Accepted);

        Assert.Empty(core.State.Waits);
        Assert.Equal("approve", core.ActionDecisionState("merge"));
        Assert.Equal([new CancelStep("merge"), new StartStep("merge", 1)], core.Advance());

        // The answer is carried across a hand-over.
        var json = JsonSerializer.Serialize(core.Snapshot());
        core = RunCore.Resume(Lib.Libraries, Probe.Ref("merging"), JsonSerializer.Deserialize<CarriedCore>(json)!);
        Assert.Equal("approve", core.ActionDecisionState("merge"));

        Assert.True(core.Apply(new StepCompleted("merge", "merged")).Accepted);
        core.Advance();
        Assert.Equal(RunStatus.Completed, core.State.Status);
    }

    [Fact]
    public void An_approval_names_who_gave_it_and_an_approved_merge_that_did_not_happen_raises_another_decision()
    {
        var core = AtDecision();
        core.Advance();
        var first = Assert.Single(core.State.Waits).Id;
        Assert.Null(core.ScopeFacts("merge").GateActor);

        Assert.True(core.Answer(new AnswerArgs(first, "alice", ActionDecisions.Approve)).Accepted);
        Assert.Equal(("approve", "alice"), (core.ScopeFacts("merge").GateState, core.ScopeFacts("merge").GateActor));
        core.Advance();

        // The code host refused the engine's merge: a person is asked again, in the same execution, and the first answer is spent.
        Assert.True(core.Apply(new ActionDecisionRequested("merge", "the code host refused")).Accepted);
        var second = Assert.Single(core.State.Waits);
        Assert.NotEqual(first, second.Id);
        Assert.Equal(("open", (string?)null), (core.ScopeFacts("merge").GateState, core.ScopeFacts("merge").GateActor));
        Assert.Equal([new StartStep("merge", 1)], core.Advance());

        Assert.True(core.Answer(new AnswerArgs(second.Id, "bob", ActionDecisions.Approve)).Accepted);
        Assert.Equal(("approve", "bob"), (core.ScopeFacts("merge").GateState, core.ScopeFacts("merge").GateActor));
        Assert.Equal(1, core.State.Steps["merge"].Executions);
    }

    /// <summary>The merge step asks about a commit that lacks evidence, and the state is carried across a hand-over.</summary>
    static RunCore AtDecisionWithoutEvidence()
    {
        var core = Lib.Start("merging");
        core.Advance();
        Assert.True(core.Apply(new ActionDecisionRequested("merge", "without evidence?", ActionDecisions.WithoutEvidence)).Accepted);
        core.Advance();
        return RunCore.Resume(Lib.Libraries, Probe.Ref("merging"), JsonSerializer.Deserialize<CarriedCore>(JsonSerializer.Serialize(core.Snapshot()))!);
    }

    [Fact]
    public void Without_evidence_merging_anyway_needs_a_reason_and_restarts_the_step_and_a_plain_approval_is_no_answer()
    {
        var core = AtDecisionWithoutEvidence();
        var wait = Assert.Single(core.State.Waits);
        Assert.Equal(["check_again", "merge_anyway", "reject"], core.Describe(wait).Choices);
        Assert.Equal(["merge_anyway", "reject"], core.Describe(wait).ReasonRequired!);
        Assert.Equal("merge: 'approve' is not an answer to its decision (check_again, merge_anyway, reject)", core.Check(new DecisionAnswered("merge", ActionDecisions.Approve)));

        Assert.True(core.Answer(new AnswerArgs(wait.Id, "ada", ActionDecisions.MergeAnyway, Reason: "lint is broken")).Accepted);

        Assert.Equal(("merge_anyway", "ada"), (core.ScopeFacts("merge").GateState, core.ScopeFacts("merge").GateActor));
        Assert.Contains(core.State.Trace, t => t.Kind == "answered" && t.Detail == "merge_anyway by ada: lint is broken");
        Assert.Equal([new CancelStep("merge"), new StartStep("merge", 1)], core.Advance());
        // With the evidence in place there is nothing to override.
        Assert.NotNull(AtDecision().Check(new DecisionAnswered("merge", ActionDecisions.MergeAnyway)));
    }

    [Fact]
    public void Without_evidence_checking_again_ends_the_step_checks_failed()
    {
        var core = AtDecisionWithoutEvidence();

        Assert.True(core.Apply(new DecisionAnswered("merge", ActionDecisions.CheckAgain)).Accepted);

        Assert.Equal([new CancelStep("merge"), new EndRun(RunStatus.Failed)], core.Advance());
        Assert.Equal("checks_failed", core.State.Steps["merge"].Current!.Outcome);
    }

    [Fact]
    public void Rejecting_ends_the_step_declined_and_cancels_its_watch()
    {
        var core = AtDecision();
        core.Advance();

        Assert.True(core.Apply(new DecisionAnswered("merge", ActionDecisions.Reject)).Accepted);

        Assert.Empty(core.State.Waits);
        Assert.Equal([new CancelStep("merge"), new EndRun(RunStatus.Rejected)], core.Advance());
        Assert.Equal("declined", core.State.Steps["merge"].Current!.Outcome);
    }

    [Fact]
    public void A_merge_on_the_code_host_before_the_answer_closes_the_decision_as_answered_there_and_the_run_continues()
    {
        var core = AtDecision();
        core.Advance();

        Assert.True(core.Apply(new StepCompleted("merge", "merged")).Accepted);

        Assert.Empty(core.State.Waits);
        var wait = Assert.Single(core.State.Trace, t => t.Kind == "answered");
        Assert.Equal("on the code host, not through Feature Flow: merge ended merged before ticket.merge_action was answered", wait.Detail);
        Assert.DoesNotContain(core.State.Trace, t => t.Kind == "escalated");
        core.Advance();
        Assert.Equal(RunStatus.Completed, core.State.Status);
    }

    [Fact]
    public void A_failed_watch_closes_its_decision_without_an_answer()
    {
        var core = AtDecision();
        core.Advance();

        Assert.True(core.Apply(new StepCannotAnswer("merge", "the pull request cannot be read")).Accepted);

        Assert.Equal(WaitKind.Intervention, Assert.Single(core.State.Waits).Kind);
        Assert.DoesNotContain(core.State.Trace, t => t.Kind == "answered");
        Assert.Contains(core.State.Trace, t => t is { Kind: "wait_closed", StepId: "merge" });
    }
}
