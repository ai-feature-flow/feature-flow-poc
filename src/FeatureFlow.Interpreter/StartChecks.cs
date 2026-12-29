using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;
using FeatureFlow.Validation;

namespace FeatureFlow.Interpreter;

/// <summary>What the API checks before a root run starts: the problems that refuse it, and the run's tracker issue.</summary>
public sealed record StartCheck(IReadOnlyList<string> Problems, string? TrackerIssue);

/// <summary>What a run is given, checked against its template before it starts: its parameters, its repositories and its tracker issue.</summary>
internal static class StartChecks
{
    /// <summary>
    /// Before a root run starts: checks 18 and 38 alone, so the API refuses a start that the engine would refuse for its
    /// parameters or repositories, with the same messages (LOG 495); and the run's tracker issue (LOG 501), the value of the parameter the template names
    /// in <c>metadata.tracker_parameter</c>, or <c>run.TrackerIssue</c> when it names none. A requested tracker issue that is
    /// not that value is refused. A template that does not load is left to the engine, which reports why.
    /// </summary>
    public static StartCheck CheckStart(LibrarySet libraries, LibraryReference template, RunInfo run)
    {
        var d = new DiagnosticBag();
        if (PlanLoader.LoadTemplate(libraries, template, new DiagnosticBag(), new LoadOptions(run.Parameters, run.Repositories, [])) is not { } plan)
            return new StartCheck([], run.TrackerIssue);
        CheckRun(plan, run, d);
        var problems = d.Where(x => x.Blocks).Select(x => x.Message).ToList();
        if (plan.Document.TrackerParameter is not { } name
            || (run.Parameters.GetValueOrDefault(name) ?? plan.Document.Parameter(name)?.Default) is not YScalar { IsNull: false } value)
            return new StartCheck(problems, run.TrackerIssue);
        if (run.TrackerIssue is { } requested && requested != value.Text)
            problems.Add($"tracker_issue '{requested}' is not parameter {name} '{value.Text}', which is this template's tracker issue; give only {name}");
        return new StartCheck(problems, value.Text);
    }

    /// <summary>The checks of a template against what its run is given: 18, its parameters, and 38, its repositories.</summary>
    public static void CheckRun(Plan plan, RunInfo run, DiagnosticBag d)
    {
        CheckParameters(plan, run, d);
        if (plan.Document.MultiRepositoryTemplate is { } several && run.Repositories.Count > 1)
            d.Add(Checks.OneRepository, $"{plan.Document.Reference} delivers one repository, but the run has {run.Repositories.Count} "
                + $"({string.Join(", ", run.Repositories)}); use {several.Text} for several", several.Location);
    }

    /// <summary>
    /// Check 18 at run start: every required parameter is bound, and every literal value has its declared type,
    /// a <c>number</c> being a whole number (LOG 76). A value given by an expression is checked when it is read.
    /// </summary>
    static void CheckParameters(Plan plan, RunInfo run, DiagnosticBag d)
    {
        foreach (var decl in plan.Document.Parameters)
        {
            var node = run.Parameters.GetValueOrDefault(decl.Name) ?? decl.Default;
            if (node is null)
            {
                if (decl.Required)
                    d.Add(Checks.RequiredParameters, $"required parameter '{decl.Name}' is not bound", decl.Location);
                continue;
            }

            if (node.IsSingleKeyMap("expr", out _))
                continue;
            try
            {
                Values.FromNode(node, decl.Type);
            }
            catch (EvaluationException e)
            {
                d.Add(Checks.RequiredParameters, $"parameter '{decl.Name}' ({decl.Type}): {e.Message}", node.Location);
            }
        }
    }
}
