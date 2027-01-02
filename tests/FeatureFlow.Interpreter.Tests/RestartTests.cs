using FeatureFlow.Interpreter.Wire;

namespace FeatureFlow.Interpreter.Tests;

/// <summary>Restarting an ended run from its stored state (docs/05 section 5): <see cref="RunCore.Restart"/>.</summary>
public class RestartTests
{
    const string Line = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: line, level: ticket }
        artifact_types: [std:artifact_types/requirements]
        defaults:
          routes:
            by_class: { failure: { escalate: true }, blocked: { escalate: true } }
          limits: { attempts: 1 }
        steps:
          - id: design
            agent: { role: std:roles/planner, task: std:tasks/repair_failures }
            outcomes: { done: success, stuck: blocked }
            produces: [{ name: notes, type: std:artifact_types/requirements }]
          - id: build
            action: test.run
            routes: { failed: { end: failed } }
          - id: review
            protected: true
            agent: { role: std:roles/reviewer, task: std:tasks/repair_failures }
            outcomes: { accepted: success, rejected: failure }
          - id: ship
            action: repo.inspect
            routes: { inspected: { end: completed } }
        """;

    const string Fan = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: fan, level: epic }
        steps:
          - id: fan
            parallel:
              branches:
                - { id: a, action: test.run }
                - { id: b, action: test.run }
                - { id: c, action: test.run }
            routes: { completed: ship, any_failed: { end: failed } }
          - id: ship
            action: repo.inspect
            routes: { inspected: { end: completed } }
        """;

    const string Triage = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: triage, level: ticket }
        artifact_types: [std:artifact_types/triage]
        steps:
          - id: person_triage
            decision: { type: findings.triage, prompt: std:prompts/findings_triage }
            produces: { triaged: [{ name: person_triage, type: std:artifact_types/triage }] }
            outcomes: { triaged: success, wait: failure }
            routes: { wait: { end: rejected } }
          - id: apply
            action: findings.triage
            with: { from: person_triage, complete: true }
            consumes: [{ name: person_triage }]
            routes:
              applied: { end: completed }
              invalid: person_triage
        """;

    static readonly Probe Lib = new("restart", ("line", Line), ("fan", Fan), ("triage", Triage));

    static RunInput Succeed(string id) => id switch
    {
        "design" => new StepCompleted(id, "done", Artifacts: new Dictionary<string, string> { ["notes"] = "ref-notes" }),
        "review" => new StepCompleted(id, "accepted"),
        "ship" => new StepCompleted(id, "inspected"),
        _ => new StepCompleted(id, "passed"),
    };

    /// <summary>The ended run's state as it is stored, written and read back.</summary>
    static CarriedCore StateOf(RunCore core) => RunCore.ReadState(RunCore.WriteState(core.Snapshot()));

    static RunCore Restarted(string template, RunCore ended, string? step)
    {
        var (core, error) = RunCore.Restart(Lib.Libraries, Probe.Ref(template), StateOf(ended), "run-2", new RestartPoint("run-1", "ref-state", step, "ann", "fixed the build"));
        Assert.Null(error);
        return core!;
    }

    static string Refused(string template, RunCore ended, string step) =>
        RunCore.Restart(Lib.Libraries, Probe.Ref(template), StateOf(ended), "run-2", new RestartPoint("run-1", "ref-state", step, "ann", null)).Refusal?.Error ?? "not refused";

    /// <summary>The line run until its build fails, which ends it.</summary>
    static RunCore FailedLine()
    {
        var core = Lib.Start("line");
        new Driver(core) { Respond = (id, _) => id == "build" ? new StepCompleted(id, "failed") : Succeed(id) }.Run();
        Assert.Equal(RunStatus.Failed, core.Status);
        return core;
    }

    [Fact]
    public void A_failed_run_goes_on_from_the_chosen_step_with_what_it_had()
    {
        var ended = FailedLine();
        var core = Restarted("line", ended, "build");

        Assert.Equal("run-2", core.Run.Id);
        Assert.Equal("ff/ticket/run-1", core.WorkBranch());
        Assert.Equal([("restarted", "build", null), ("kept", "design", core.State.Steps["design"].Current!.Outcome)], core.State.Trace.Select(t => (t.Kind, t.StepId, t.Outcome)));
        Assert.Equal("ref-notes", core.State.Steps["design"].Current!.Artifacts["notes"]);
        // The build used its only attempt in the ended run: it is counted afresh, and its executions go on.
        new Driver(core) { Respond = (id, _) => Succeed(id) }.Run();
        Assert.Equal(["build", "review", "ship"], Driver.Path(core));
        Assert.Equal(2, core.State.Steps["build"].Executions);
        Assert.Equal(RunStatus.Completed, core.Status);
    }

    [Fact]
    public void A_step_with_nothing_to_do_takes_its_outcomes_route_and_keeps_its_reason_in_a_run_restarted_after_it()
    {
        List<string> Path(string? reason, out RunCore core)
        {
            core = Lib.Start("line");
            new Driver(core)
            {
                Respond = (id, _) => id switch
                {
                    "build" => new StepCompleted(id, "passed", NothingToDo: reason),
                    "review" => null,
                    _ => Succeed(id),
                },
            }.Run();
            return Driver.Path(core).ToList();
        }

        var ordinary = Path(null, out _);
        Assert.Equal(ordinary, Path("no analyser set up", out var skipped));
        Assert.Equal(["design", "build", "review"], ordinary);
        // Recorded as completed with a reason, never as a person's skip.
        var ended = Assert.Single(skipped.State.Trace, t => t is { StepId: "build", Kind: "completed" });
        Assert.Equal(("passed", "no analyser set up"), (ended.Outcome, ended.NothingToDo));
        Assert.DoesNotContain(skipped.State.Trace, t => t.Kind == "skipped");

        skipped.Apply(new RunAborted("wrong"));
        var kept = Restarted("line", skipped, "review").State.Trace.Where(t => t.Kind == "kept");
        Assert.Equal([("design", null), ("build", "no analyser set up")], kept.Select(t => (t.StepId, t.NothingToDo)));
    }

    [Fact]
    public void An_aborted_run_goes_on_and_a_re_run_begins_at_the_first_step()
    {
        var core = Lib.Start("line");
        new Driver(core) { Respond = (id, _) => id == "build" ? null : Succeed(id) }.Run();
        core.Apply(new RunAborted("wrong"));
        // The abort's cancellations are not taken yet: the state is stored all the same.
        var again = Restarted("line", core, "build");
        new Driver(again) { Respond = (id, _) => Succeed(id) }.Run();
        Assert.Equal(["build", "review", "ship"], Driver.Path(again));

        var whole = Restarted("line", core, null);
        Assert.DoesNotContain(whole.State.Trace, t => t.Kind == "kept");
        new Driver(whole) { Respond = (id, _) => Succeed(id) }.Run();
        Assert.Equal(["design", "build", "review", "ship"], Driver.Path(whole));
    }

    [Fact]
    public void A_restarted_run_keeps_who_answered_a_decision_it_does_not_ask_again()
    {
        var ended = Lib.Start("triage");
        ended.Advance();
        Assert.True(ended.Answer(new AnswerArgs(Assert.Single(ended.State.Waits).Id, "alice", "triaged",
            Artifacts: new Dictionary<string, string> { ["person_triage"] = "ref-triage" })).Accepted);
        ended.Advance();
        ended.Apply(new RunAborted("wrong"));

        var core = Restarted("triage", ended, "apply");
        Assert.Contains(new StartStep("apply", 2), core.Advance());
        var held = Assert.Single(core.ScopeFacts("apply").Artifacts);
        Assert.Equal(("ref-triage", "alice"), (held.Reference, held.AnsweredBy));
    }

    [Fact]
    public void A_restarted_run_that_ends_can_be_restarted_on_the_same_branch()
    {
        var second = Restarted("line", FailedLine(), "build");
        new Driver(second) { Respond = (id, _) => new StepCompleted(id, "failed") }.Run();
        Assert.Equal(RunStatus.Failed, second.Status);
        Assert.Equal("ff/ticket/run-1", Restarted("line", second, "design").WorkBranch());
    }

    [Fact]
    public void A_restart_past_a_protected_step_still_to_run_is_refused()
    {
        Assert.Contains("leave protected step review unrun", Refused("line", FailedLine(), "ship"));
        Assert.Contains("'nope' is not a step", Refused("line", FailedLine(), "nope"));
    }

    [Fact]
    public void A_restart_goes_past_protected_steps_once_they_are_confirmed_with_a_reason()
    {
        var state = StateOf(FailedLine());
        (RunCore? Core, Refused? Refusal) Ship(string? reason, params string[] skips) =>
            RunCore.Restart(Lib.Libraries, Probe.Ref("line"), state, "run-2", new RestartPoint("run-1", "ref-state", "ship", "ann", reason, skips));

        // What the ended run was doing has stopped: a restart cancels nothing.
        var asked = Ship("reviewed by hand").Refusal!.Confirm!;
        Assert.Equal<string>(["review"], asked.Skips);
        Assert.Equal<string>([], asked.Cancels);
        Assert.Contains("it needs a reason", Ship(null, "review").Refusal!.Error);

        var core = Ship("reviewed by hand", "review").Core!;
        Assert.Equal([("passed_over", "review"), ("restarted", "ship")], core.State.Trace.Take(2).Select(t => (t.Kind, t.StepId)));
        new Driver(core) { Respond = (id, _) => Succeed(id) }.Run();
        Assert.Equal(["ship"], Driver.Path(core));
        Assert.Equal(RunStatus.Completed, core.Status);
    }

    [Fact]
    public void An_incomplete_run_goes_on_from_a_step_before_what_is_protected()
    {
        // A run that ended incomplete was at no step (F9), so every protected step counts as still to run.
        var state = StateOf(FailedLine()) with { Status = "incomplete", StoppedAt = null };
        (RunCore? Core, Refused? Refusal) At(string step) => RunCore.Restart(Lib.Libraries, Probe.Ref("line"), state, "run-2", new RestartPoint("run-1", "ref-state", step, "ann", null));
        Assert.Contains("leave protected step review unrun", At("ship").Refusal!.Error);
        var again = At("build").Core!;
        new Driver(again) { Respond = (id, _) => Succeed(id) }.Run();
        Assert.Equal(["build", "review", "ship"], Driver.Path(again));
    }

    [Theory]
    [InlineData("fan")]
    [InlineData("b")]
    public void A_restart_at_or_in_a_failed_parallel_runs_only_what_did_not_succeed(string step)
    {
        var core = Lib.Start("fan");
        var id = core.Plan.AllSteps.Single(s => s.Id == step || s.Id.EndsWith("." + step, StringComparison.Ordinal)).Id;
        new Driver(core) { Respond = (s, _) => new StepCompleted(s, s.EndsWith('b') ? "failed" : s == "ship" ? "inspected" : "passed") }.Run();
        Assert.Equal(RunStatus.Failed, core.Status);

        var again = Restarted("fan", core, id);
        Assert.Equal(2, again.State.Trace.Count(t => t.Kind == "kept"));
        new Driver(again) { Respond = (s, _) => new StepCompleted(s, s == "ship" ? "inspected" : "passed") }.Run();
        Assert.Equal(2, Driver.Path(again).Count);
        Assert.EndsWith("b", Driver.Path(again)[0]);
        Assert.Equal(RunStatus.Completed, again.Status);
    }

    [Fact]
    public void A_parallel_that_was_running_is_restarted_whole_never_inside()
    {
        var core = Lib.Start("fan");
        var driver = new Driver(core) { Respond = (s, _) => s.EndsWith('a') ? new StepCompleted(s, "passed") : null };
        driver.Run();
        core.Apply(new RunAborted("wrong"));
        var inside = core.Plan.AllSteps.First(s => s.Id.EndsWith('b')).Id;
        Assert.Contains("go to fan", Refused("fan", core, inside));

        var again = Restarted("fan", core, "fan");
        new Driver(again) { Respond = (s, _) => new StepCompleted(s, s == "ship" ? "inspected" : "passed") }.Run();
        Assert.Equal(3, Driver.Path(again).Count);
        Assert.Equal(RunStatus.Completed, again.Status);
    }
}
