using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Validation.Tests;

/// <summary>Every std template and fragment loads with no blocking error (docs/11, M1).</summary>
public class StdLibraryTests
{
    [Fact]
    public void Std_validates_with_no_diagnostics()
    {
        var result = LibraryValidator.ValidateLibrary(Std.Root);

        Assert.True(result.Diagnostics.Count == 0, Std.Describe(result));
        Assert.Equal(["std:templates/epic_delivery", "std:templates/project_delivery", "std:templates/quick_ticket", "std:templates/ticket_delivery"],
            result.Plans.Keys.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("templates", "ticket_delivery")]
    [InlineData("templates", "quick_ticket")]
    [InlineData("templates", "epic_delivery")]
    [InlineData("templates", "project_delivery")]
    [InlineData("fragments", "baseline")]
    [InlineData("fragments", "plan_and_validate")]
    [InlineData("fragments", "standard_review")]
    [InlineData("fragments", "fix_loop")]
    [InlineData("fragments", "verify_and_review")]
    [InlineData("fragments", "merge_into_parent")]
    [InlineData("fragments", "plan_children")]
    [InlineData("fragments", "trace")]
    [InlineData("fragments", "deliver_in_order")]
    public void Each_template_and_fragment_loads_on_its_own(string type, string name)
    {
        var result = LibraryValidator.ValidateItem(Std.Root, new LibraryReference("std", type, name));

        Assert.False(result.HasErrors, Std.Describe(result));
        Assert.Single(result.Plans);
    }

    /// <summary>
    /// Every step has a plain name and a description, as written: fragment uses, a <c>for_each</c>'s own step and the step
    /// <c>plan.expand</c> makes included.
    /// </summary>
    [Fact]
    public void Every_std_step_has_a_name_and_a_description()
    {
        var library = Library.Library.Open(Std.Root, new DiagnosticBag())!;
        var steps = ((string[])["templates", "fragments"])
            .SelectMany(type => library.Names(type).SelectMany(name => Steps(library.Yaml(type, name)!))).ToList();

        Assert.Contains(steps, s => s["action"].ScalarText() == "run.child");
        Assert.Empty(steps.Where(s => string.IsNullOrWhiteSpace(s["name"].ScalarText()) || string.IsNullOrWhiteSpace(s["description"].ScalarText()))
            .Select(s => $"{s.Location}: {s["id"].ScalarText()}"));

        static IEnumerable<YMap> Steps(YNode node) => node switch
        {
            YMap m => (StepReader.FormKeys.Any(m.Has) ? [m] : Array.Empty<YMap>()).Concat(m.Entries.SelectMany(e => Steps(e.Value))),
            YSeq q => q.Items.SelectMany(Steps),
            _ => [],
        };
    }

    [Fact]
    public void A_steps_description_is_kept_as_written_in_the_plan_and_must_be_text()
    {
        static string Template(string description) => $$"""
            api_version: feature-flow/v1
            kind: template
            metadata: { name: probe, level: ticket }
            steps:
              - id: tests
                name: Run the tests
                description: {{description}}
                action: test.run
                routes: { failed: { end: failed }, baseline_failed: { end: failed } }
            """;

        var (_, plan, d) = Std.Probe(Template("\"Runs {{ every }} test: twice.\""));
        Assert.DoesNotContain(d, x => x.Blocks);
        Assert.Equal(("Run the tests", "Runs {{ every }} test: twice."), (plan.Steps[0].Name, plan.Steps[0].Description));

        var refused = Std.Probe(Template("[a, list]")).Diagnostics;
        Assert.Contains(refused, x => x.Blocks && x.Message.Contains("description must be a string", StringComparison.Ordinal));
    }

    /// <summary>A version constraint in a reference is refused at load, naming it, rather than accepted and never checked (LOG 487).</summary>
    [Fact]
    public void A_version_constraint_in_a_templates_reference_is_refused_naming_it()
    {
        var result = Std.Mutate(new Std.Edit("templates/ticket_delivery.yaml", "task: std:tasks/implement_ticket", "task: std@>=1.0.0:tasks/implement_ticket"));

        Assert.Contains(result.Diagnostics, d => d.Blocks && d.Message.Contains(
            "'std@>=1.0.0:tasks/implement_ticket': a version constraint in a reference (@>=1.0.0) is not supported in version 1; remove it", StringComparison.Ordinal));
    }

    /// <summary>No outcome escalates by default but <c>attempts_exhausted</c> (L6, LOG 263): a fix loop that leaves <c>findings.triage</c>'s <c>invalid</c> unrouted is refused like any other.</summary>
    [Fact]
    public void A_fix_loop_that_leaves_findings_triage_invalid_unrouted_is_check_7()
    {
        var result = Std.Mutate(
            new Std.Edit("fragments/fix_loop.yaml", "      invalid: triage                             # names a finding the ledger does not hold: back to its producer\n", ""),
            new Std.Edit("fragments/fix_loop.yaml", "      invalid: verify_fix\n", ""));

        Assert.Contains(result.Diagnostics, d => d.Blocks && d.Check == Checks.OutcomeRouted && d.Message.Contains("'invalid'", StringComparison.Ordinal));
    }

    [Fact]
    public void An_unrouted_outcome_is_check_7()
    {
        var result = Std.Mutate(new Std.Edit("fragments/verify_and_review.yaml", "      passed: review\n      failed: repair\n", "      passed: review\n"));

        Assert.Contains(result.Diagnostics, d => d.Blocks && d.Check == Checks.OutcomeRouted && d.Message.Contains("'failed'", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_std_fragment_and_template_is_covered()
    {
        var files = Directory.GetFiles(Path.Combine(Std.Root, "fragments"), "*.yaml")
            .Concat(Directory.GetFiles(Path.Combine(Std.Root, "templates"), "*.yaml"));

        Assert.Equal(13, files.Count());
    }

    [Fact]
    public void Fragments_expand_with_prefixed_ids_and_for_each_branches()
    {
        var plan = LibraryValidator.ValidateLibrary(Std.Root).Plans["std:templates/ticket_delivery"];
        var ids = plan.AllSteps.Select(s => s.Id).ToList();

        Assert.Contains("plan.plan", ids);
        Assert.Contains("verify.fix.verify_fix", ids);
        Assert.Contains("deliver.merge", ids);
        // standard_review's for_each over a ticket's three default angles (docs/08 section 6.4)
        Assert.Equal(3, ids.Count(id => id.StartsWith("verify.review.review_", StringComparison.Ordinal) && id.EndsWith(".assess", StringComparison.Ordinal)));
    }

    [Fact]
    public void Route_defaults_follow_list_order_and_classes()
    {
        var plan = LibraryValidator.ValidateLibrary(Std.Root).Plans["std:templates/ticket_delivery"];
        Model.Plans.Resolved Route(string step, string outcome) =>
            plan.AllSteps.Single(s => s.Id == step).ResolvedRoutes.Single(r => r.Outcome == outcome).Target;

        // RW13: a success outcome with no route goes to the next step in list order.
        Assert.Equal(new Model.Plans.ResolvedStep("implement", false), Route("approve_spec", "approved"));
        // A route the template writes: the implementer's blocked goes back to the planner, keeping the branch (LOG 507).
        Assert.Equal(new Model.Plans.ResolvedStep("plan.plan", false), Route("implement", "blocked"));
        // The template's class default: blocked escalates, once the step routes it no other way.
        var unrouted = Std.Mutate(Std.WithoutBlockedToPlan).Plans["std:templates/ticket_delivery"];
        Assert.Equal(new Model.Plans.ResolvedEscalate(null, null),
            unrouted.AllSteps.Single(s => s.Id == "implement").ResolvedRoutes.Single(r => r.Outcome == "blocked").Target);
        // A fragment exit routed by the caller: merge_into_parent's reverify goes back to verification.
        Assert.Equal(new Model.Plans.ResolvedStep("verify.tests", false), Route("deliver.retest", "failed"));
        // Failed CI checks go to the repair agent before anything is verified again.
        Assert.Equal(new Model.Plans.ResolvedStep("deliver.repair", false), Route("deliver.checks", "failed"));
        // The engine default for attempts_exhausted.
        Assert.Equal(new Model.Plans.ResolvedEscalate(null, null), Route("implement", "attempts_exhausted"));
        // A route to a fragment use enters its first step.
        Assert.Equal(new Model.Plans.ResolvedStep("plan.plan", true), Route("approve_spec", "rejected"));
        // A branch step's unrouted outcome is reported to the join, not escalated (docs/03 section 8.1).
        Assert.Equal(new Model.Plans.ResolvedBranchEnd("verify.review.review"), Route("verify.review.review_0.assess", "blocked"));
        Assert.Equal(new Model.Plans.ResolvedBranchEnd("verify.review.review"), Route("verify.review.review_0.record", "unavailable"));
    }

    /// <summary>
    /// A template's parameter that only its child runs read is used (docs/03 section 9.2): epic_delivery's ticket_angles, which
    /// ticket_delivery declares. Renamed in the ticket, it reaches no child and check 34 reports it.
    /// </summary>
    [Fact]
    public void A_parameter_is_unused_unless_the_plan_or_a_childs_template_takes_it()
    {
        Assert.Empty(LibraryValidator.ValidateLibrary(Std.Root).Diagnostics);

        var renamed = Std.Mutate(
            new Std.Edit("templates/ticket_delivery.yaml", "  ticket_angles:", "  angles:"),
            new Std.Edit("templates/ticket_delivery.yaml", "params.ticket_angles", "params.angles"));

        var unused = Assert.Single(renamed.Diagnostics);
        Assert.Equal((Checks.UnusedParameter, "parameter 'ticket_angles' is declared but never used"), (unused.Check, unused.Message));
        Assert.EndsWith("templates/epic_delivery.yaml", unused.Location!.File, StringComparison.Ordinal);
    }

    [Fact]
    public void A_fragment_step_leaves_by_its_exit_not_by_the_callers_defaults()
    {
        // The ticket routes verify_and_review's escalated exit; fix_loop's blocked triager must reach that
        // route through fix_loop's and verify_and_review's escalated exits (LOG 72).
        var result = Std.Mutate(new Std.Edit("templates/ticket_delivery.yaml",
            "    routes:\n      ready: trace\n", "    routes:\n      ready: trace\n      escalated: { end: failed }\n"), Std.WithoutBlockedToPlan);
        Assert.False(result.HasErrors, Std.Describe(result));
        var plan = result.Plans["std:templates/ticket_delivery"];

        Model.Plans.Resolved Route(string step, string outcome) =>
            plan.AllSteps.Single(s => s.Id == step).ResolvedRoutes.Single(r => r.Outcome == outcome).Target;

        Assert.Equal(new Model.Plans.ResolvedEnd("failed"), Route("verify.fix.triage", "blocked"));
        Assert.Equal(new Model.Plans.ResolvedEnd("failed"), Route("verify.repair", "blocked"));
        // A step that is not in a fragment still takes the template's default.
        Assert.Equal(new Model.Plans.ResolvedEscalate(null, null), Route("implement", "blocked"));
    }

    [Fact]
    public void A_branch_with_no_defaults_reports_every_outcome_to_the_join()
    {
        var root = Path.Combine(Path.GetTempPath(), "ff-branch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "templates"));
        Directory.CreateDirectory(Path.Combine(root, "decision_types"));
        try
        {
            File.WriteAllText(Path.Combine(root, "library.yaml"), "name: probe\nversion: 0.1.0\n");
            File.WriteAllText(Path.Combine(root, "decision_types", "engine.yaml"),
                "api_version: feature-flow/v1\nkind: decision_types\ndecision_types:\n  - name: \"*.escalation\"\n");
            File.WriteAllText(Path.Combine(root, "templates", "t.yaml"), """
                api_version: feature-flow/v1
                kind: template
                metadata: { name: t, level: ticket }
                steps:
                  - id: tests
                    parallel:
                      branches:
                        - { id: t1, action: test.run }
                    routes: { completed: { end: completed }, any_failed: { end: failed } }
                """);

            var result = LibraryValidator.ValidateLibrary(root);

            Assert.True(result.Diagnostics.Count == 0, Std.Describe(result));
            var t1 = result.Plans["probe:templates/t"].AllSteps.Single(s => s.Id == "t1");
            Assert.Equal(new Model.Plans.ResolvedBranchEnd("tests"), t1.ResolvedRoutes.Single(r => r.Outcome == "failed").Target);
            Assert.Equal(new Model.Plans.ResolvedBranchEnd("tests"), t1.ResolvedRoutes.Single(r => r.Outcome == "baseline_failed").Target);
            Assert.Equal(new Model.Plans.ResolvedBranchEnd("tests"), t1.ResolvedRoutes.Single(r => r.Outcome == "passed").Target);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
