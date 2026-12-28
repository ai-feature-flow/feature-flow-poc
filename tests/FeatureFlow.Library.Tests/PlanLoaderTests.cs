using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Library.Tests;

public class PlanLoaderTests
{
    static readonly string StdRoot = Path.Combine(Repository.Root, "library", "std");

    static (Plan Plan, DiagnosticBag Diagnostics) Load(string template, LoadOptions? options = null)
    {
        var d = new DiagnosticBag();
        var std = Library.Open(StdRoot, d)!;
        var plan = PlanLoader.LoadTemplate(new LibrarySet(std), new LibraryReference("std", "templates", template), d, options)!;
        return (plan, d);
    }

    [Fact]
    public void Std_has_administrators_approve_agent_patches_and_library_overrides()
    {
        // LOG 213: approving one can reach protected content and roles, which only an administrator may change directly.
        var std = Library.Open(StdRoot, new DiagnosticBag())!;
        Assert.Equal(["admin"], std.DecisionTypes.Single(t => t.Name == "*.patch_approval").DefaultRoles);
    }

    [Fact]
    public void The_manifest_and_items_are_indexed()
    {
        var d = new DiagnosticBag();
        var std = Library.Open(StdRoot, d)!;

        Assert.Empty(d);
        Assert.Equal("std", std.Name);
        Assert.Equal(["epic_delivery", "project_delivery", "quick_ticket", "ticket_delivery"], std.Names("templates"));
        Assert.Equal(12, std.Names("fragments").Count());
        Assert.Equal(3, std.Names("skills").Count());
        Assert.Contains(std.DecisionTypes, t => t.Name == "*.escalation");
        Assert.Equal(["in_progress", "code_review", "done"], std.Statuses.Select(s => s.Name));
    }

    [Fact]
    public void A_list_known_only_at_binding_expands_to_one_representative_branch()
    {
        var (plan, d) = Load("project_delivery");

        Assert.Empty(d);
        var chain = plan.AllSteps.Single(s => s.Id == "deliver.deliver");
        Assert.Equal(StepForm.Chain, chain.Form);
        Assert.False(chain.Container!.ItemsKnown);
        Assert.Single(chain.Container.Branches);
    }

    [Fact]
    public void A_list_reached_through_literal_defaults_is_expanded_in_full()
    {
        // Each template passes its angles default down to standard_review, whose for_each reads params.angles. A ticket has
        // fewer reviewers than an epic, which judges design and security on the combined branch.
        Assert.Equal(["correctness", "tests", "specification"], Angles(Load("ticket_delivery").Plan));
        Assert.Equal(["correctness", "design", "tests", "security", "specification"], Angles(Load("epic_delivery").Plan));
    }

    [Theory]
    [InlineData("ticket_delivery", "ticket_angles")]
    [InlineData("epic_delivery", "epic_angles")]
    public void The_review_angles_given_at_run_start_are_the_reviewers_of_the_plan(string template, string parameter)
    {
        var given = new Dictionary<string, YNode> { [parameter] = YamlWriter.Read("[security, performance]") };

        var (plan, d) = Load(template, new LoadOptions(given));

        Assert.Empty(d);
        Assert.Equal(["security", "performance"], Angles(plan));
    }

    static IEnumerable<string> Angles(Plan plan)
    {
        var review = plan.AllSteps.Single(s => s.Id == "verify.review.review").Container!;
        Assert.True(review.ItemsKnown);
        return review.Branches.Select(b => ((YScalar)b.Scope.Item!).Text);
    }

    [Fact]
    public void Fragment_parameters_are_substituted_as_literals()
    {
        var (plan, _) = Load("epic_delivery");

        var planner = plan.AllSteps.Single(s => s.Id == "tickets.plan");
        Assert.Equal("std:tasks/plan_epic_tickets", planner.Agent!.Task!.Text);
        var produced = planner.Produces.Single(p => p.Name == "child_requirements");
        Assert.Equal("std:artifact_types/delivery_plan", produced.Type!.Text);
        Assert.Equal("epic.ticket_plan_approval", plan.AllSteps.Single(s => s.Id == "tickets.approve").Decision!.Type);
    }

    [Fact]
    public void Protection_on_a_use_covers_every_step_of_the_fragment()
    {
        var (plan, _) = Load("ticket_delivery");

        Assert.All(plan.AllSteps.Where(s => s.Id.StartsWith("verify.", StringComparison.Ordinal)), s => Assert.True(s.Protected, s.Id));
        Assert.False(plan.AllSteps.Single(s => s.Id == "implement").Protected);
    }
}
