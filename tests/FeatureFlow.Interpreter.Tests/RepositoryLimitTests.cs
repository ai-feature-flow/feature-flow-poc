using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Interpreter.Tests;

/// <summary>
/// Check 38: a run of a template that delivers one repository is refused when it has several, naming the template to use
/// instead (<c>metadata.multi_repository_template</c>), so no work is left untested and unmerged. Children start the same way.
/// </summary>
public class RepositoryLimitTests
{
    static readonly LibrarySet Std = new(Library.Library.Open(Probe.StdRoot, new DiagnosticBag())!);

    static (RunCore? Core, string Refusals) Start(string template, params string[] repositories)
    {
        var parameters = new Dictionary<string, YNode>
        {
            [template == "ticket_delivery" ? "ticket_id" : template == "epic_delivery" ? "epic_name" : "project_name"] = YamlWriter.Read("billing"),
        };
        var (core, diagnostics) = RunCore.Start(Std, new LibraryReference("std", "templates", template), new RunInfo("run-1", repositories, parameters));
        return (core, string.Join("\n", diagnostics.Where(x => x.Blocks)));
    }

    [Theory]
    [InlineData("ticket_delivery")]
    [InlineData("epic_delivery")]
    public void A_ticket_or_epic_over_two_repositories_is_refused_naming_the_project_template(string template)
    {
        var (core, refusals) = Start(template, "acme/api", "acme/web");

        Assert.Null(core);
        Assert.Contains($"check {Checks.OneRepository} ", refusals, StringComparison.Ordinal);
        Assert.EndsWith($"std:templates/{template} delivers one repository, but the run has 2 (acme/api, acme/web); use std:templates/project_delivery for several",
            refusals, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ticket_delivery", "acme/api")]
    [InlineData("epic_delivery", "acme/api")]
    [InlineData("project_delivery", "acme/api", "acme/web")]
    public void A_run_its_template_can_deliver_starts(string template, params string[] repositories)
    {
        var (core, refusals) = Start(template, repositories);

        Assert.True(core is not null, refusals);
    }
}
