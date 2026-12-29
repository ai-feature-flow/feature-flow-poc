using FeatureFlow.Model;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Interpreter.Tests;

/// <summary>
/// What moved from the Temporal shell into the core (A2, review F8): the artifacts a step consumes and check 32, the artifacts
/// the run produced, a step's specification and an action's scope, and child runs started, carried, ended and cancelled.
/// </summary>
public class ShellToCoreTests
{
    const string Artifacts = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: artifacts, level: ticket }
        artifact_types: [std:artifact_types/delivery_plan]
        defaults:
          routes:
            by_class: { failure: { escalate: true }, blocked: { escalate: true } }
        steps:
          - id: plan
            agent: { role: std:roles/planner, task: std:tasks/repair_failures }
            outcomes: { planned: success, blocked: blocked }
            produces: [{ name: notes, type: std:artifact_types/delivery_plan }]
            routes: { planned: use }
          - id: use
            agent: { role: std:roles/planner, task: std:tasks/repair_failures }
            consumes: [{ name: notes }, { name: contract, from: parent }, { name: extra, optional: true }, { name: findings_ledger }]
            outcomes: { planned: success, blocked: blocked }
            routes: { planned: ship }
          - id: ship
            action: artifact.import
            consumes: [{ name: notes }]
            routes: { imported: { end: completed } }
        """;

    const string Child = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: child, level: ticket }
        steps:
          - id: only
            action: artifact.import
            routes: { imported: { end: completed } }
        """;

    const string Parent = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: parent, level: epic }
        defaults:
          routes:
            by_class: { failure: { escalate: true }, blocked: { escalate: true } }
        steps:
          - id: kid
            action: run.child
            with: { template: probe:templates/child, repositories: [api], parameters: {} }
            routes: { completed: { end: completed } }
        """;

    static readonly Probe Lib = new("shell-to-core", ("artifacts", Artifacts), ("child", Child), ("parent", Parent), ("pulls", Pulls),
        ("bad_child", BadChild), ("bad_expand", BadExpand), ("revising", Revising), ("elsewhere", ElsewhereParent));

    /// <summary>A planner that revises its own last plan (<c>from: previous</c>) when the step after it is blocked.</summary>
    const string Revising = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: revising, level: ticket }
        artifact_types: [std:artifact_types/delivery_plan]
        defaults:
          routes:
            by_class: { failure: { escalate: true }, blocked: { escalate: true } }
        steps:
          - id: plan
            agent: { role: std:roles/planner, task: std:tasks/repair_failures }
            consumes: [{ name: notes, from: previous, optional: true }]
            outcomes: { planned: success, blocked: blocked }
            produces: [{ name: notes, type: std:artifact_types/delivery_plan }]
            limits: { attempts: 5 }
          - id: build
            agent: { role: std:roles/planner, task: std:tasks/repair_failures }
            consumes: [{ name: notes }, { name: notes, from: previous }]
            outcomes: { planned: success, blocked: blocked }
            routes: { planned: { end: completed }, blocked: plan }
            limits: { attempts: 9 }
        """;

    [Fact]
    public void A_step_entered_again_consumes_the_artifact_its_previous_execution_produced_as_previous_name()
    {
        var core = Lib.Start("revising");
        core.Advance();
        Assert.Equal([new ConsumedArtifact("previous/notes", "notes", true, false, null)], core.Consumed("plan"));
        Assert.Null(core.MissingConsumed("plan"));

        void Plan(string reference)
        {
            Assert.True(core.Apply(new StepCompleted("plan", "planned", RunCore.ZeroOutputs(core.StepById("plan")!), new Dictionary<string, string> { ["notes"] = reference })).Accepted);
            core.Advance();
        }

        Plan("sha256:first");
        // build needs a previous plan, which the first plan has none of yet: check 32 names it by its key.
        Assert.Equal("check 32 (consumed artifacts exist): build consumes previous/notes, which no step has produced", core.MissingConsumed("build"));
        Assert.True(core.Apply(new StepCompleted("build", "blocked")).Accepted);
        core.Advance();

        // The planner runs again: its own last plan is previous/notes; nothing is current, since re-entry cleared it (DR12).
        Assert.Equal([new ConsumedArtifact("previous/notes", "notes", true, false, "sha256:first")], core.Consumed("plan"));
        Plan("sha256:second");
        Assert.Equal(
            [new ConsumedArtifact("notes", "notes", false, false, "sha256:second"), new ConsumedArtifact("previous/notes", "notes", false, false, "sha256:first")],
            core.Consumed("build"));
        Assert.Null(core.MissingConsumed("build"));
        Assert.Equal("sha256:first", core.ScopeFacts("build").Consumed["previous/notes"]);
    }

    [Fact]
    public void Previous_is_the_latest_earlier_artifact_of_the_name_past_an_execution_without_one_and_is_carried()
    {
        var core = Lib.Start("revising");
        core.Advance();
        Assert.True(core.Apply(new StepCompleted("plan", "planned", RunCore.ZeroOutputs(core.StepById("plan")!), new Dictionary<string, string> { ["notes"] = "sha256:first" })).Accepted);
        core.Advance();
        Assert.True(core.Apply(new StepCompleted("build", "blocked")).Accepted);
        core.Advance();

        // The re-plan reports blocked with no plan, and a person retries it: its execution 2 holds nothing, so previous/notes
        // is still execution 1's (LOG 505), here and after a hand-over.
        Assert.True(core.Apply(new StepCompleted("plan", "blocked")).Accepted);
        core.Advance();
        Assert.True(core.Apply(new InterventionAnswered(Assert.Single(core.State.Waits).Id, new Recovery(RecoveryKind.Retry))).Accepted);
        core.Advance();
        Assert.Equal(3, core.State.Steps["plan"].Executions);
        Assert.Equal("sha256:first", core.Consumed("plan").Single().Reference);

        var resumed = RunCore.Resume(Lib.Libraries, Probe.Ref("revising"), core.Snapshot());
        Assert.Equal("sha256:first", resumed.Consumed("plan").Single().Reference);
    }

    /// <summary>
    /// A step whose allowance is spent escalates naming what sent it back: another step's outcome with its summary, cut as an
    /// escalating outcome's is (LOG 510).
    /// </summary>
    [Fact]
    public void An_exhausted_step_s_intervention_names_the_outcome_that_sent_it_back()
    {
        static string Exhaust(string summary)
        {
            var core = Lib.Start("revising");
            core.Advance();
            for (var i = 1; i < 10; i++)
            {
                Assert.True(core.Apply(new StepCompleted("plan", "planned", RunCore.ZeroOutputs(core.StepById("plan")!), new Dictionary<string, string> { ["notes"] = $"sha256:{i}" })).Accepted);
                core.Advance();
                Assert.True(core.Apply(new StepCompleted("build", "blocked", Summary: summary)).Accepted);
                if (core.Advance().OfType<RaiseIntervention>().SingleOrDefault() is { } raised)
                    return raised.Reason;
            }

            throw new InvalidOperationException("the planner's allowance was never spent");
        }

        Assert.Equal("attempts exhausted (build reported blocked: the contract has no refunds endpoint)", Exhaust("the contract has no refunds endpoint"));
        var cut = Exhaust(new string('x', 2000));
        Assert.StartsWith("attempts exhausted (build reported blocked: xxx", cut, StringComparison.Ordinal);
        Assert.EndsWith(" [...])", cut, StringComparison.Ordinal);
        Assert.Equal("attempts exhausted ()".Length + 500, cut.Length);
    }

    // Inputs that load (an expression is checked when it is evaluated) and that evaluate, at step start, to values outside
    // the action's contract: a list for run.child's tracker_issue, a run id for plan.expand's shape (LOG 488).
    const string BadChild = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: bad_child, level: epic }
        defaults:
          routes:
            by_class: { failure: { escalate: true }, blocked: { escalate: true } }
        steps:
          - id: kid
            action: run.child
            with: { template: probe:templates/child, tracker_issue: { expr: "run.repositories" } }
            routes: { completed: { end: completed } }
        """;

    const string ElsewhereParent = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: elsewhere, level: project }
        parameters:
          where: { type: array, required: true }
        defaults:
          routes:
            by_class: { failure: { escalate: true }, blocked: { escalate: true } }
        steps:
          - id: kid
            action: run.child
            with: { template: probe:templates/child, repositories: { expr: "params.where" } }
            routes: { completed: { end: completed } }
        """;

    const string BadExpand = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: bad_expand, level: ticket }
        defaults:
          routes:
            by_class: { failure: { escalate: true }, blocked: { escalate: true } }
        steps:
          - id: expand
            action: plan.expand
            with:
              from: tiers
              shape: { expr: "run.id" }
              target: expand
              on_other: done
              step: { action: test.run, with: { tier_tags: ["$.tier"] } }
          - id: done
            action: artifact.import
            routes: { imported: { end: completed } }
        """;

    /// <summary>
    /// std's review angles go down a run tree by name (docs/03 section 9.2): one given to a project reaches its epics and their
    /// tickets, and one not given is not passed, so the child's template gives its default.
    /// </summary>
    [Theory]
    [InlineData("project_delivery", "project_name", "epic_delivery")]
    [InlineData("epic_delivery", "epic_name", "ticket_delivery")]
    public void A_child_takes_the_ticket_angles_its_parent_was_given_or_its_own_default(string parent, string name, string child)
    {
        Dictionary<string, object?> Child(params (string Name, string Yaml)[] given)
        {
            var parameters = given.Append((name, "billing")).ToDictionary(p => p.Item1, p => YamlWriter.Read(p.Item2));
            var (core, diagnostics) = RunCore.Start(Lib.Libraries, new LibraryReference("std", "templates", parent), new RunInfo("run-1", ["acme/api"], parameters));
            Assert.True(core is not null, string.Join("\n", diagnostics));
            return core!.ChildParameters($"std:templates/{child}", new Dictionary<string, object?>());
        }

        Assert.DoesNotContain("ticket_angles", Child().Keys);
        Assert.Equal(["security"], Assert.IsAssignableFrom<IEnumerable<object?>>(Child(("ticket_angles", "[security]"))["ticket_angles"]));
    }

    [Fact]
    public void A_run_child_step_whose_inputs_evaluate_outside_its_contract_cannot_start_its_child()
    {
        var core = Lib.Start("bad_child");
        Assert.Equal([new StartChild("kid", 1)], core.Advance());

        var (spec, error) = core.ChildSpec("kid", 1);

        Assert.Null(spec);
        Assert.Contains("check 31", error, StringComparison.Ordinal);
        Assert.Contains("run.child input 'tracker_issue' must be a string, not a list", error, StringComparison.Ordinal);
    }

    /// <summary>
    /// Every child start passes here, whatever wrote its step: a template, a patch or an expanded list. The run merges only its own
    /// repositories, so a child's work in another would be lost.
    /// </summary>
    [Theory]
    [InlineData("[acme/web]", "acme/web", "acme/api")]
    [InlineData("[acme/api, acme/web]", "acme/web", "acme/api", "acme/client")]
    [InlineData("[api]", "api", "acme/api", "other/api")]
    public void A_child_in_a_repository_that_is_not_the_run_s_cannot_start(string given, string named, params string[] repositories)
    {
        var core = Elsewhere(given, repositories);
        Assert.Equal([new StartChild("kid", 1)], core.Advance());

        var (spec, error) = core.ChildSpec("kid", 1);

        Assert.Null(spec);
        Assert.Contains($"the child names repository {named}, which is not one of this run's ({string.Join(", ", repositories)})", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[API, Acme/Client]", "acme/api", "acme/client")]
    [InlineData("[acme/client]", "acme/client")]
    public void A_child_names_the_run_s_repositories_in_any_case_or_by_their_last_part(string given, params string[] expected)
    {
        var core = Elsewhere(given, "acme/api", "acme/client");
        core.Advance();

        var (spec, error) = core.ChildSpec("kid", 1);

        Assert.Null(error);
        Assert.Equal(expected, spec!.Repositories);
    }

    /// <summary>A run over <paramref name="repositories"/> whose child is given <paramref name="child"/>, a list known only when it starts.</summary>
    static RunCore Elsewhere(string child, params string[] repositories) =>
        Lib.Start("elsewhere", run: Probe.Run(repositories) with { Parameters = new Dictionary<string, YNode> { ["where"] = YamlWriter.Read(child) } });

    [Fact]
    public void A_plan_expand_step_whose_inputs_evaluate_outside_its_contract_cannot_start()
    {
        var core = Lib.Start("bad_expand");
        Assert.Equal([new StartStep("expand", 1)], core.Advance());

        var (spec, error) = core.StepSpec("expand");

        Assert.Null(spec);
        Assert.Contains("check 31", error, StringComparison.Ordinal);
        Assert.Contains("plan.expand input 'shape' must be one of parallel, chain, not 'run-1'", error, StringComparison.Ordinal);
    }

    /// <summary>
    /// Check 31 at step start, the one place it is applied to an engine action's inputs (LOG 488): values that load (an
    /// expression, or a literal only the action's rule across inputs refuses) and that do not satisfy the action's contract
    /// once evaluated stop the step before any activity runs.
    /// </summary>
    [Theory]
    [InlineData("wait.condition", "{ pull_request: approved, poll_every: { expr: \"'1ms'\" } }", "met", "wait.condition input 'poll_every' must be at least 5s")]
    [InlineData("ci.checks", "{ poll_every: { expr: \"'0s'\" } }", "passed", "ci.checks input 'poll_every' must be at least 5s")]
    [InlineData("ci.checks", "{ poll_every: { expr: \"'4900ms'\" } }", "passed", "ci.checks input 'poll_every' must be at least 5s")]
    [InlineData("wait.condition", "{ pull_request: approved, checks: passed }", "met", "wait.condition takes exactly one condition of pull_request, checks or tracker, not 2")]
    [InlineData("test.run", "{ tier_tags: { expr: \"'unit'\" } }", "passed", "test.run input 'tier_tags' must be a list, not 'unit'")]
    [InlineData("analysis.run", "{ fail_on: { expr: \"'sometimes'\" } }", "passed", "analysis.run input 'fail_on' must be one of new_issues, any_issues, never, not 'sometimes'")]
    [InlineData("findings.record", "{ reopen_on: { expr: \"'sometimes'\" } }", "recorded", "findings.record input 'reopen_on' must be one of code_change, always, never, not 'sometimes'")]
    [InlineData("findings.triage", "{ states: [] }", "applied", "findings.triage input 'states' must name one or more of open, fixed, declined, escalated")]
    [InlineData("findings.triage", "{ states: [open, resolved] }", "applied", "findings.triage input 'states' must name one or more of open, fixed, declined, escalated")]
    [InlineData("tracker.update", "{ op: { expr: \"'delete'\" }, issue: MEM-1 }", "done", "tracker.update input 'op' must be one of create, update, transition, link, comment, not 'delete'")]
    public void An_engine_actions_inputs_outside_its_contract_at_step_start_stop_the_step_before_it_runs(string action, string with, string success, string message)
    {
        var lib = new Probe("check-31-" + action.Replace('.', '-') + "-" + Math.Abs(with.GetHashCode(StringComparison.Ordinal)), ("act", $$"""
            api_version: feature-flow/v1
            kind: template
            metadata: { name: act, level: ticket }
            defaults:
              routes:
                by_class: { failure: { escalate: true }, blocked: { escalate: true } }
            steps:
              - id: act
                action: {{action}}
                with: {{with}}
                routes: { {{success}}: { end: completed } }
            """));
        var core = lib.Start("act");
        Assert.Equal([new StartStep("act", 1)], core.Advance());

        var (spec, error) = core.StepSpec("act");

        Assert.Null(spec);
        Assert.Contains($"check 31 (step inputs satisfy the action's contract): {message}", error, StringComparison.Ordinal);
    }

    const string Pulls = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: pulls, level: ticket }
        defaults:
          routes:
            by_class: { failure: { escalate: true }, blocked: { escalate: true } }
        steps:
          - id: open
            action: scm.pull_request
            with: { title: work }
            routes: { ready: publish }
          - id: publish
            action: artifact.publish
            with: { repository: acme/docs, folder: docs, files: [] }
            routes: { published: ship }
          - id: ship
            action: artifact.import
            routes: { imported: { end: completed } }
        """;

    [Fact]
    public void An_actions_scope_names_the_work_pull_request_and_the_run_lists_every_pull_request_its_actions_opened()
    {
        var core = Lib.Start("pulls");
        core.Advance();
        foreach (var (step, outcome, pr) in new[] { ("open", "ready", "acme/api#1"), ("publish", "published", "acme/docs#2") })
        {
            var outputs = new Dictionary<string, object?>(RunCore.ZeroOutputs(core.StepById(step)!)) { ["pull_request"] = pr };
            Assert.True(core.Apply(new StepCompleted(step, outcome, outputs)).Accepted);
            core.Advance();
        }

        // Read from the descriptors (OpensPullRequest, LOG 385), not the actions' names.
        Assert.Equal(["acme/api#1"], core.ScopeFacts("ship").PullRequests);
        Assert.Equal(["acme/api#1", "acme/docs#2"], core.PullRequestsOpened());
    }

    const string Plan = "std:artifact_types/delivery_plan";

    static RunInfo ChildRun(IReadOnlyDictionary<string, string>? parentArtifacts) =>
        new("run-1", ["acme/api"], new Dictionary<string, YNode>(), ParentId: "run-0", ParentArtifacts: parentArtifacts, RootArtifacts: parentArtifacts);

    /// <summary>Runs <c>plan</c> to its end with <c>notes</c>, so <c>use</c> has started.</summary>
    static RunCore AtUse(IReadOnlyDictionary<string, string>? parentArtifacts)
    {
        var core = Lib.Start("artifacts", run: ChildRun(parentArtifacts));
        core.Advance();
        Assert.True(core.Apply(new StepCompleted("plan", "planned", RunCore.ZeroOutputs(core.StepById("plan")!), new Dictionary<string, string> { ["notes"] = "sha256:notes" })).Accepted);
        Assert.Contains(new StartStep("use", 1), core.Advance());
        return core;
    }

    [Fact]
    public void A_steps_consumed_artifacts_resolve_from_their_sources_and_check_32_names_only_a_missing_required_one()
    {
        var core = AtUse(new Dictionary<string, string> { ["contract"] = "sha256:contract" });

        Assert.Equal(
            [
                new ConsumedArtifact("notes", "notes", false, false, "sha256:notes"),
                new ConsumedArtifact("parent/contract", "contract", false, false, "sha256:contract"),
                new ConsumedArtifact("extra", "extra", true, false, null),
                new ConsumedArtifact("findings_ledger", "findings_ledger", false, true, null),
            ],
            core.Consumed("use"));
        Assert.Null(core.MissingConsumed("use"));

        var without = AtUse(null);
        Assert.Equal("check 32 (consumed artifacts exist): use consumes parent/contract, which no step has produced", without.MissingConsumed("use"));
    }

    [Fact]
    public void A_steps_spec_holds_its_contract_and_what_it_consumes_and_refuses_a_start_check_32_refuses()
    {
        var (spec, error) = AtUse(new Dictionary<string, string> { ["contract"] = "sha256:contract" }).StepSpec("use");

        Assert.Null(error);
        Assert.Equal(StepActivity.Agent, spec!.Activity);
        Assert.Equal("std:roles/planner", spec.What);
        Assert.Equal([new OutcomeFact("planned", "success"), new OutcomeFact("blocked", "blocked")], spec.Contract.Outcomes);
        Assert.Equal(new Dictionary<string, string> { ["notes"] = "sha256:notes", ["parent/contract"] = "sha256:contract", ["findings_ledger"] = "findings_ledger" },
            spec.Agent!.Consumed);
        Assert.Equal("planner", spec.Agent.Role);
        Assert.NotNull(spec.Agent.TaskText);

        var without = AtUse(null);
        Assert.StartsWith("check 32", without.StepSpec("use").Error);
        // A pre-submit check stands for the step without check 32 (docs/09 section 4.2).
        Assert.Null(without.StepSpec("use", atStart: false).Error);
    }

    [Fact]
    public void An_actions_scope_lists_the_runs_artifacts_and_with_a_submission_sees_the_submitted_files()
    {
        var core = AtUse(new Dictionary<string, string> { ["contract"] = "sha256:contract" });
        Assert.True(core.Apply(new StepCompleted("use", "planned", RunCore.ZeroOutputs(core.StepById("use")!))).Accepted);
        Assert.Contains(new StartStep("ship", 1), core.Advance());

        var (spec, _) = core.StepSpec("ship");
        Assert.Equal((StepActivity.Engine, "artifact.import"), (spec!.Activity, spec.What));
        var scope = core.ScopeFacts("ship");
        Assert.Equal([new HeldArtifact("plan", "notes", Plan, "sha256:notes", null, false)], scope.Artifacts);
        Assert.Equal(new Dictionary<string, string> { ["notes"] = "sha256:notes" }, scope.Consumed);
        Assert.Equal(["notes"], scope.Declared);
        Assert.Equal("ff/ticket/run-1", scope.WorkBranch);

        var submitted = core.ScopeFacts("ship", ("plan", new Dictionary<string, string> { ["notes"] = "sha256:submitted" }));
        Assert.Equal([new HeldArtifact("plan", "notes", Plan, "sha256:submitted", null, false)], submitted.Artifacts);
        Assert.Equal("sha256:submitted", submitted.Consumed["notes"]);
    }

    [Fact]
    public void The_artifacts_a_step_produced_are_drained_for_the_index()
    {
        var core = AtUse(null);

        Assert.Equal([new ProducedArtifact("plan", 1, "notes", Plan, "sha256:notes", null, false)], core.State.Produced);
    }

    [Fact]
    public void A_child_step_starts_its_child_which_is_carried_ends_its_step_and_is_cancelled_with_it()
    {
        var core = Lib.Start("parent");
        Assert.Equal([new StartChild("kid", 1)], core.Advance());
        var (spec, error) = core.ChildSpec("kid", 1);
        Assert.Null(error);
        Assert.Equal(("run-1.kid.1", "probe:templates/child", "acme/api"), (spec!.WorkflowId, spec.Template, Assert.Single(spec.Repositories)));
        Assert.True(core.Apply(new ChildStarted("kid", 1, spec.WorkflowId)).Accepted);
        Assert.Equal("kid", core.ChildStep("run-1.kid.1"));

        var resumed = RunCore.Resume(Lib.Libraries, Probe.Ref("parent"), core.Snapshot());
        Assert.Equal([new ChildRun("kid", 1, "run-1.kid.1")], resumed.State.Children);
        Assert.True(resumed.Apply(new ChildEnded("run-1.kid.1", RunStatus.Completed, null)).Accepted);
        Assert.Empty(resumed.State.Children);
        Assert.Equal(RunStatus.Completed, resumed.State.Status);

        Assert.True(core.Apply(new RunAborted("stop")).Accepted);
        var commands = core.Flush();
        Assert.Contains(new CancelStep("kid"), commands);
        Assert.Contains(new CancelChild("kid", "run-1.kid.1"), commands);
        Assert.Empty(core.State.Children);
    }
}
