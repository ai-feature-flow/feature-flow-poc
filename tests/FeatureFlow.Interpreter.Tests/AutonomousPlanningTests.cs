using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Interpreter.Tests;

/// <summary>
/// How far agents plan without a person (docs/05 section 6): by the level of the run whose plan it is, for its approval and
/// every later change, and never for a plan a person wrote in an interactive session.
/// </summary>
public class AutonomousPlanningTests
{
    /// <summary>A person writes the requirements and approves them; an agent plans, its plan is approved, and a child runs beside another step.</summary>
    const string Project = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: project, level: project }
        artifact_types: [std:artifact_types/requirements, std:artifact_types/work_list]
        defaults:
          routes:
            by_class: { failure: { escalate: true }, blocked: { escalate: true } }
        steps:
          - id: define
            decision:
              type: project.requirements_session
              session:
                repository: acme/api
                folder: projects/x
                files: [{ path: requirements.yaml, name: requirements, type: std:artifact_types/requirements }]
            produces: { submitted: [{ name: requirements, type: std:artifact_types/requirements }] }
            outcomes: { submitted: success, abandoned: failure }
          - id: approve
            decision: { type: project.requirements_approval }
            consumes: [{ name: requirements }]
            ratifies: { approved: [requirements] }
            outcomes: { approved: success, rejected: failure }
          - id: plan
            agent:
              role: std:roles/planner
              task: std:tasks/repair_failures
              planning: { targets: [self] }
            produces: { planned: [{ name: work_list, type: std:artifact_types/work_list }] }
            outcomes: { planned: success, blocked: blocked }
          - id: approve_list
            decision: { type: project.epic_plan_approval }
            consumes: [{ name: work_list }]
            ratifies: { approved: [work_list] }
            outcomes: { approved: success, rejected: failure }
          - id: work
            parallel:
              branches:
                - { id: kid, action: run.child, with: { template: probe:templates/planned, repositories: [acme/api], parameters: {} } }
                - { id: other, action: test.run }
          - id: ship
            action: artifact.import
            routes: { imported: { end: completed } }
        """;

    const string Planned = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: planned, level: epic }
        artifact_types: [std:artifact_types/work_list]
        defaults:
          routes:
            by_class: { failure: { escalate: true }, blocked: { escalate: true } }
        steps:
          - id: plan
            agent:
              role: std:roles/planner
              task: std:tasks/repair_failures
              planning: { targets: [self, parent] }
            produces: { planned: [{ name: work_list, type: std:artifact_types/work_list }] }
            outcomes: { planned: success, blocked: blocked }
          - id: approve
            decision: { type: epic.ticket_plan_approval }
            consumes: [{ name: work_list }]
            ratifies: { approved: [work_list] }
            outcomes: { approved: success, rejected: failure }
          - id: ship
            action: artifact.import
            routes: { imported: { end: completed } }
        """;

    static string PlannedWithGate(string name, string gate) => Planned.ReplaceLineEndings("\n").Replace("name: planned,", $"name: {name},", StringComparison.Ordinal)
        .Replace("    decision: { type: epic.ticket_plan_approval }\n", gate.ReplaceLineEndings("\n"), StringComparison.Ordinal);

    static readonly Probe Lib = new("autonomous-planning", ("project", Project), ("planned", Planned),
        ("rewritten", PlannedWithGate("rewritten", """
                decision:
                  type: epic.ticket_plan_approval
                  session: { repository: acme/api, folder: epics/x, files: [{ path: list.yaml, name: work_list, type: std:artifact_types/work_list }] }
                produces: { approved: [{ name: work_list, type: std:artifact_types/work_list }] }

            """)),
        ("annotated", PlannedWithGate("annotated", """
                decision: { type: epic.ticket_plan_approval }
                produces: { approved: [{ name: final_list, type: std:artifact_types/work_list }] }

            """)));

    static readonly Dictionary<string, string> WorkList = new() { ["work_list"] = "artifact:list" };

    static RunCore Start(string template, params string[] autonomous)
    {
        // Every approval rule allows auto-resolution, which decides nothing here: a plan approval follows the level alone.
        var core = Lib.Start(template, new RunOptions { AutonomousLevels = autonomous, AutoResolve = _ => true });
        core.Advance();
        return core;
    }

    static PatchDocument Patch(string change, string? resumeAt, string by = "plan")
    {
        var d = new DiagnosticBag();
        var patch = PatchReader.Read(YamlText.Parse($"""
            api_version: feature-flow/v1
            kind: patch
            metadata: {"{"} proposed_by: {"{"} type: agent, step_id: {by} {"}"}, reason: the list grew {"}"}
            base_revision: 1
            {(resumeAt is null ? "" : $"resume_at: {resumeAt}")}
            changes: [{change}]
            """, "patch.yaml", d)!, d);
        Assert.True(patch is not null && !d.HasErrors, string.Join("\n", d));
        return patch!;
    }

    const string Harmless = "{ op: set, target: ship, field: limits, value: { attempts: 2 } }";

    static void Answer(RunCore core, string step, string outcome, Dictionary<string, string>? artifacts = null)
    {
        var wait = Assert.Single(core.State.Waits, w => w.StepId == step);
        var answered = core.Answer(new AnswerArgs(wait.Id, "ann", outcome, Artifacts: artifacts));
        Assert.True(answered.Accepted, string.Join("; ", answered.Errors));
        core.Advance();
    }

    [Fact]
    public void By_default_the_plan_and_every_change_to_it_wait_for_a_person()
    {
        var plan = Start("planned");
        Assert.True(plan.Apply(new StepCompleted("plan", "planned", Artifacts: WorkList)).Accepted);
        plan.Advance();
        Assert.Equal((WaitKind.Gate, "approve"), (Assert.Single(plan.State.Waits).Kind, plan.State.Waits[0].StepId));

        var change = Start("planned", "ticket", "project");
        var result = change.Apply(new StepCompleted("plan", "planned", Artifacts: WorkList, Patch: Patch(Harmless, "approve")));
        Assert.Equal(PatchStatus.Pending, result.Patch!.Status);
        Assert.Equal("a person approves every change to a plan at level epic", Assert.Single(change.State.Waits).Reason);
    }

    [Fact]
    public void At_an_autonomous_level_neither_waits_and_the_record_says_why()
    {
        var core = Start("planned", "epic");
        Assert.Equal(PatchStatus.Applied, core.Apply(new StepCompleted("plan", "planned", Artifacts: WorkList, Patch: Patch(Harmless, "approve"))).Patch!.Status);

        Assert.Equal([new StartStep("ship", 1)], core.Advance().OfType<StartStep>());
        Assert.Empty(core.State.Waits);
        Assert.Contains(core.State.Trace, t => t is { Kind: "patch_applied", StepId: "plan", Detail: "revision 2, by agent, without a person (policy.planning.levels.epic is autonomous): the list grew" });
        Assert.Contains(core.State.Trace, t => t is { Kind: "auto_resolved", StepId: "approve", Detail: "approved by policy, without a person (policy.planning.levels.epic is autonomous)" });
    }

    /// <summary>An approval only a person can give, one with a session of its own or whose approval produces an artifact, waits at an autonomous level too.</summary>
    [Theory]
    [InlineData("rewritten")]
    [InlineData("annotated")]
    public void An_approval_that_takes_something_from_a_person_waits_at_an_autonomous_level(string template)
    {
        var core = Start(template, "epic");
        Assert.True(core.Apply(new StepCompleted("plan", "planned", Artifacts: WorkList)).Accepted);

        core.Advance();

        Assert.Equal("approve", Assert.Single(core.State.Waits).StepId);
        Assert.DoesNotContain(core.State.Trace, t => t.Kind == "auto_resolved");
    }

    /// <summary>What a person wrote stays a person's to change when the run that ended is restarted.</summary>
    [Fact]
    public void A_restarted_run_still_knows_a_person_wrote_its_plan()
    {
        var ended = Start("project", "project");
        Answer(ended, "define", "submitted", new() { ["requirements"] = "artifact:requirements" });
        Answer(ended, "approve", "approved");
        ended.Apply(new RunAborted("wrong"));

        var (core, error) = RunCore.Restart(Lib.Libraries, Probe.Ref("project"), RunCore.ReadState(RunCore.WriteState(ended.Snapshot())), "run-2",
            new RestartPoint("run-1", "ref", "plan", "ann", null), new RunOptions { AutonomousLevels = ["project"] });
        Assert.True(core is not null, error?.Error);
        core!.Advance();

        var result = core.Apply(new StepCompleted("plan", "planned", Artifacts: WorkList, Patch: Patch(Harmless, "approve_list")));
        Assert.Equal(PatchStatus.Pending, result.Patch!.Status);
        Assert.Equal("a person wrote this plan in an interactive session (define)", Assert.Single(core.State.Waits).Reason);
    }

    /// <summary>
    /// Even with the project level autonomous: what a person submitted is approved by a person, an agent's own list is not, and a
    /// child's change to the plan waits while the child and the step beside it carry on.
    /// </summary>
    [Fact]
    public void A_change_to_an_interactively_made_plan_waits_and_independent_work_carries_on()
    {
        var core = Start("project", "project", "epic");
        Answer(core, "define", "submitted", new() { ["requirements"] = "artifact:requirements" });
        Answer(core, "approve", "approved");
        Assert.True(core.Apply(new StepCompleted("plan", "planned", Artifacts: WorkList)).Accepted);
        foreach (var start in core.Advance().OfType<StartChild>())
            core.Apply(new ChildStarted(start.StepId, start.Execution, "run-1.kid.1"));
        Assert.Contains(core.State.Trace, t => t is { Kind: "auto_resolved", StepId: "approve_list" });

        Assert.Equal(PatchStatus.Pending, core.Apply(new ChildPatchProposed("kid", Patch(Harmless, null), "plan")).Patch!.Status);

        var wait = Assert.Single(core.State.Waits);
        Assert.Equal("a person wrote this plan in an interactive session (define)", wait.Reason);
        Assert.True(core.Apply(new StepCompleted("other", "passed", RunCore.ZeroOutputs(core.StepById("other")!))).Accepted);
        Assert.True(core.Apply(new ChildEnded("run-1.kid.1", RunStatus.Completed, null)).Accepted);
        Assert.Equal([new StartStep("ship", 1)], core.Advance().OfType<StartStep>());
        Assert.Equal((1, wait), (core.State.Revision, Assert.Single(core.State.Waits)));
    }

    /// <summary>The setting is the organisation's: no patch reaches it, not even at an autonomous level.</summary>
    [Theory]
    [InlineData("{ op: replace, target: ship, step: { id: ship_2, agent: { role: std:roles/planner, task: std:tasks/repair_failures, planning: { targets: [self], review: auto } }, outcomes: { done: success } } }", "review")]
    [InlineData("{ op: insert, before: ship, step: { id: gate, decision: { type: epic.ticket_plan_approval, auto: approved }, consumes: [{ name: work_list }], ratifies: { approved: [work_list] }, outcomes: { approved: success, rejected: failure } } }", "policy.planning.levels")]
    public void An_agent_cannot_change_the_setting(string change, string refusal)
    {
        var core = Start("planned", "epic");

        var result = core.Apply(new StepCompleted("plan", "planned", Artifacts: WorkList, Patch: Patch(change, "approve")));

        Assert.False(result.Accepted);
        Assert.Contains(refusal, string.Join("; ", result.Errors), StringComparison.Ordinal);
    }
}
