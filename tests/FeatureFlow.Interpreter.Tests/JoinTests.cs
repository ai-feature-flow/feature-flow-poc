namespace FeatureFlow.Interpreter.Tests;

/// <summary>Ready steps, starting on first completion, joins and chains (docs/02 section 2.1; docs/03 section 8).</summary>
public class JoinTests
{
    static string Fan(string join, int? max = null) => $$"""
        api_version: feature-flow/v1
        kind: template
        metadata: { name: fan_{{join}}, level: ticket }
        steps:
          - id: fan
            parallel:
              join: {{join}}
              {{(max is null ? "" : $"max_concurrency: {max}")}}
              branches:
                - { id: a, action: test.run }
                - { id: b, action: test.run }
                - { id: c, action: test.run }
            routes: { completed: { end: completed }, any_failed: { end: failed } }
        """;

    const string Chain = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: chain, level: ticket }
        steps:
          - id: each
            for_each:
              items: [unit, component, e2e]
              mode: chain
              step: { action: test.run, with: { tier_tags: [{ expr: "item" }] } }
            routes: { completed: { end: completed }, any_failed: { end: failed } }
        """;

    const string Mixed = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: mixed, level: ticket }
        steps:
          - id: both
            parallel:
              branches:
                - id: ask
                  decision: { type: delivery.partial_recovery, prompt: std:prompts/partial_delivery }
                  outcomes: { retry: success, revert: failure }
                - { id: work, action: test.run }
            routes: { completed: { end: completed }, any_failed: { end: failed } }
        """;

    static readonly Probe Lib = new("joins",
        ("fan_all", Fan("all", 2)), ("fan_any", Fan("any", 2)), ("fan_2", Fan("2")), ("chain", Chain), ("mixed", Mixed),
        ("mixed_any", MixedAny), ("ordered", Ordered("ordered", "all")), ("ordered_one", Ordered("ordered_one", "1")));

    /// <summary>b needs a, d needs b; c is independent. Listed with d first, so the list's order is not what orders them.</summary>
    static string Ordered(string name, string join) => $$"""
        api_version: feature-flow/v1
        kind: template
        metadata: { name: {{name}}, level: ticket }
        steps:
          - id: fan
            parallel:
              join: {{join}}
              branches:
                - { id: d, action: test.run, depends_on: [b_work] }
                - { id: b, name: b_work, action: test.run, depends_on: [a_work] }
                - { id: a, name: a_work, action: test.run }
                - { id: c, action: test.run }
            routes: { completed: { end: completed }, any_failed: { escalate: true } }
        """;

    static List<string> Started(IEnumerable<Command> commands) => commands.OfType<StartStep>().Select(s => s.StepId).ToList();

    [Fact]
    public void A_branch_starts_only_when_the_branches_it_depends_on_have_succeeded_and_independent_ones_run_together()
    {
        var core = Lib.Start("ordered");
        Assert.Equal(["a", "c"], Started(core.Advance()));

        core.Apply(new StepCompleted("c", "passed"));
        Assert.Empty(Started(core.Advance()));
        core.Apply(new StepCompleted("a", "passed"));
        Assert.Equal(["b"], Started(core.Advance()));
        core.Apply(new StepCompleted("b", "passed"));
        Assert.Equal(["d"], Started(core.Advance()));
        core.Apply(new StepCompleted("d", "passed"));
        core.Advance();

        Assert.Equal(RunStatus.Completed, core.State.Status);
    }

    [Fact]
    public void A_branch_whose_dependency_failed_does_not_start_and_runs_once_a_person_has_the_dependency_run_again()
    {
        var core = Lib.Start("ordered");
        core.Advance();
        core.Apply(new StepCompleted("a", "failed"));
        // The independent branch goes on; the join waits for it alone.
        Assert.Empty(Started(core.Advance()));
        Assert.Empty(core.State.Waits);
        core.Apply(new StepCompleted("c", "passed"));
        core.Advance();

        var wait = Assert.Single(core.State.Waits);
        Assert.Equal("fan", wait.StepId);
        Assert.Equal([BranchStatus.Cancelled, BranchStatus.Cancelled, BranchStatus.Failed, BranchStatus.Succeeded], core.State.Containers["fan"].Branches);
        Assert.Contains(core.State.Trace, t => t is { Kind: "branch_blocked", StepId: "fan", Detail: "branch 1 does not start: it depends on branch 2, which did not succeed" });

        Assert.True(core.Apply(new InterventionAnswered(wait.Id, new Recovery(RecoveryKind.GoTo, "a"))).Accepted);
        Assert.Equal(["a"], Started(core.Advance()));
        core.Apply(new StepCompleted("a", "passed"));
        Assert.Equal(["b"], Started(core.Advance()));
        core.Apply(new StepCompleted("b", "passed"));
        Assert.Equal(["d"], Started(core.Advance()));
        core.Apply(new StepCompleted("d", "passed"));
        core.Advance();
        Assert.Equal(RunStatus.Completed, core.State.Status);
        Assert.Equal(1, core.State.Steps["c"].Executions);
    }

    [Theory]
    [InlineData("passed", true)]
    [InlineData("failed", false)]
    public void A_dependency_a_person_skips_counts_by_the_outcome_they_chose(string outcome, bool starts)
    {
        var core = Lib.Start("ordered");
        Assert.True(core.Apply(new StepSkipped("a", outcome, "sam", "done by hand", false)).Accepted);

        Assert.Equal(starts ? ["c", "b"] : ["c"], Started(core.Advance()).OrderByDescending(x => x));
    }

    [Fact]
    public void A_join_that_can_no_longer_be_met_without_the_held_back_branches_fails()
    {
        var core = Lib.Start("ordered_one");
        core.Advance();
        core.Apply(new StepCompleted("a", "failed"));
        core.Apply(new StepCompleted("c", "failed"));
        core.Advance();

        Assert.Contains(core.State.Trace, t => t is { Kind: "completed", StepId: "fan", Detail: "any_failed" });
    }

    const string MixedAny = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: mixed_any, level: ticket }
        steps:
          - id: both
            parallel:
              join: any
              branches:
                - id: ask
                  decision: { type: delivery.partial_recovery, prompt: std:prompts/partial_delivery }
                  outcomes: { retry: success, revert: failure }
                - { id: work, action: test.run }
            routes: { completed: { end: completed }, any_failed: { end: failed } }
        """;

    [Fact]
    public void A_join_that_decides_closes_the_decisions_still_open_in_its_branches()
    {
        var core = Lib.Start("mixed_any");
        core.Advance();

        core.Apply(new StepCompleted("work", "passed"));
        var commands = core.Advance();

        Assert.Equal(RunStatus.Completed, core.State.Status);
        Assert.Contains(commands, c => c is CloseWait { StepId: "ask" });
        Assert.Empty(core.State.Waits);
    }

    [Fact]
    public void A_waiting_branch_starts_as_soon_as_a_running_one_ends()
    {
        var core = Lib.Start("fan_all");
        Assert.Equal([new StartStep("a", 1), new StartStep("b", 1)], core.Advance().OfType<StartStep>());

        core.Apply(new StepCompleted("a", "passed"));

        // c starts while b is still running: no batch waits for its slowest member.
        Assert.Equal([new StartStep("c", 1)], core.Advance().OfType<StartStep>());
        Assert.Contains("b", core.State.InFlight);
    }

    [Fact]
    public void Join_all_completes_when_every_branch_succeeds_and_fails_if_any_does_not()
    {
        var passing = Lib.Start("fan_all");
        new Driver(passing) { Respond = (id, _) => new StepCompleted(id, "passed") }.Run();
        var failing = Lib.Start("fan_all");
        new Driver(failing) { Respond = (id, _) => new StepCompleted(id, id == "b" ? "failed" : "passed") }.Run();

        Assert.Equal(RunStatus.Completed, passing.State.Status);
        Assert.Equal(RunStatus.Failed, failing.State.Status);
        Assert.Equal(["a", "b", "c"], Driver.Path(failing));
    }

    [Fact]
    public void Join_any_completes_on_the_first_success_and_cancels_the_rest()
    {
        var core = Lib.Start("fan_any");
        core.Advance();
        core.Apply(new StepCompleted("a", "failed"));
        core.Advance();
        core.Apply(new StepCompleted("b", "passed"));

        var commands = core.Advance();

        Assert.Equal(RunStatus.Completed, core.State.Status);
        Assert.Contains(new CancelStep("c"), commands);
    }

    [Fact]
    public void Join_n_fails_as_soon_as_n_successes_are_impossible()
    {
        var core = Lib.Start("fan_2");
        new Driver(core) { Respond = (id, _) => new StepCompleted(id, id == "c" ? "passed" : "failed") }.Run();

        Assert.Equal(RunStatus.Failed, core.State.Status);
        Assert.Equal(["a", "b", "c"], Driver.Path(core));
        Assert.Contains(core.State.Trace, t => t is { Kind: "completed", StepId: "fan", Detail: "any_failed" });
    }

    [Fact]
    public void A_chain_runs_items_in_order_and_stops_at_the_first_that_does_not_succeed()
    {
        var all = Lib.Start("chain");
        new Driver(all) { Respond = (id, _) => new StepCompleted(id, "passed") }.Run();
        var stopped = Lib.Start("chain");
        new Driver(stopped) { Respond = (id, _) => new StepCompleted(id, id == "each_1" ? "failed" : "passed") }.Run();

        Assert.Equal(["each_0", "each_1", "each_2"], Driver.Path(all));
        Assert.Equal(RunStatus.Completed, all.State.Status);
        Assert.Equal(["each_0", "each_1"], Driver.Path(stopped));
        Assert.Equal(RunStatus.Failed, stopped.State.Status);
    }

    [Fact]
    public void An_open_decision_does_not_block_other_steps()
    {
        var core = Lib.Start("mixed");
        var first = core.Advance();
        Assert.Contains(first, c => c is OpenGate { StepId: "ask", Execution: 1 });
        Assert.Contains(new StartStep("work", 1), first);

        Assert.True(core.Apply(new StepCompleted("work", "passed")).Accepted);
        core.Advance();
        Assert.Equal(RunStatus.Running, core.State.Status);
        Assert.True(core.Apply(new DecisionAnswered("ask", "retry")).Accepted);
        core.Advance();

        Assert.Equal(RunStatus.Completed, core.State.Status);
    }

    [Fact]
    public void An_answer_must_be_a_declared_outcome()
    {
        var core = Lib.Start("mixed");
        core.Advance();

        var result = core.Apply(new DecisionAnswered("ask", "approve"));

        Assert.False(result.Accepted);
    }
}
