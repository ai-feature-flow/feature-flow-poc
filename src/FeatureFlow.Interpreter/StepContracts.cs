using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;

namespace FeatureFlow.Interpreter;

/// <summary>
/// What a step must report (docs/03 section 7, docs/04 section 3.3), and whether what it reported, or what a person answered, does.
/// </summary>
internal static class StepContracts
{
    public static StepContractFacts Contract(Step step)
    {
        var zero = ZeroOutputs(step);
        return new StepContractFacts(
            step.Outcomes().Where(o => o.Name != Actions.AttemptsExhausted).Select(o => new OutcomeFact(o.Name, o.Class.Name())).ToList(),
            zero.Keys.ToDictionary(n => n, n => OutputType(step, n) ?? "dyn"),
            step.Produces.Select(p => new ArtifactPromise(p.Outcome, p.Name, p.Type?.Reference?.ToString())).ToList(),
            zero,
            step.Outputs.Select(o => o.Name).ToList());
    }

    /// <summary>
    /// The declared type of an output: the step's declaration, an engine output of agent steps (docs/04 section
    /// 3.6), or an action's published output. "dyn" for an action whose outputs docs/04 does not list; null when
    /// the step cannot publish it.
    /// </summary>
    public static string? OutputType(Step step, string name)
    {
        if (step.Outputs.FirstOrDefault(o => o.Name == name) is { } declared)
            return declared.Type;
        return step.Form switch
        {
            StepForm.Agent => Actions.AgentEngineOutputs.FirstOrDefault(o => o.Name == name)?.Type,
            StepForm.Action => step.Descriptor?.OutputType(name),
            _ => null,
        };
    }

    /// <summary>
    /// Every output a step publishes, at its type's zero value: its declared outputs, the engine's outputs of an
    /// agent step (docs/04 section 3.6; <c>coverage_known</c> true) and an action's published outputs. What a
    /// fake or recording provider reports when nothing else is given, as the re-drive runner does (LOG 75).
    /// </summary>
    public static Dictionary<string, object?> ZeroOutputs(Step step)
    {
        var names = step.Outputs.Select(o => o.Name).ToList();
        if (step.Form == StepForm.Agent)
            names.AddRange(Model.Actions.AgentEngineOutputs.Select(o => o.Name));
        else if (step.Descriptor?.Outputs is { } fixedOutputs)
            names.AddRange(fixedOutputs.Select(o => o.Name));
        var outputs = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var name in names.Distinct())
            outputs[name] = name == "coverage_known" ? true : OutputType(step, name) switch
            {
                "number" => 0L,
                "boolean" => false,
                "string" => "",
                "array" => new List<object?>(),
                _ => null,
            };
        return outputs;
    }

    /// <summary>Checks an outcome, outputs and artifacts against the step's contract (docs/09 section 3, output contracts).</summary>
    public static Dictionary<string, object?> CheckOutputs(Step step, StepCompleted c, List<string> errors)
    {
        var outcome = step.Outcomes().FirstOrDefault(o => o.Name == c.Outcome && o.Name != Actions.AttemptsExhausted);
        if (outcome is null)
            errors.Add($"{step.Id}: '{c.Outcome}' is not an outcome of the step ({string.Join(", ", step.Outcomes().Where(o => o.Name != Actions.AttemptsExhausted).Select(o => o.Name))})");

        var outputs = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in c.Outputs ?? new Dictionary<string, object?>())
        {
            var type = OutputType(step, name);
            if (type is null)
            {
                errors.Add($"{step.Id}: output '{name}' is not declared");
                continue;
            }

            var (converted, error) = Values.Convert(value, type == "dyn" ? null : type);
            if (error is not null)
                errors.Add($"{step.Id}: output '{name}': {error}");
            else
                outputs[name] = converted;
        }

        if (outcome is { Class: OutcomeClass.Success })
            foreach (var declared in step.Outputs.Where(o => !outputs.ContainsKey(o.Name) && c.Outputs?.ContainsKey(o.Name) != true))
                errors.Add($"{step.Id}: declared output '{declared.Name}' was not reported (LOG 79)");

        if (outcome is not null)
        {
            var promised = step.Produces.Where(p => p.Outcome == c.Outcome || (p.Outcome is null && outcome.Class == OutcomeClass.Success)).Select(p => p.Name).ToHashSet();
            var given = (c.Artifacts ?? new Dictionary<string, string>()).Keys.ToHashSet();
            // A run.child step holds its child's artifacts, which its own contract does not list (docs/03 section 9.3).
            foreach (var name in given.Except(promised).Where(_ => step.Descriptor?.Handling != ActionHandling.ChildRun).Order(StringComparer.Ordinal))
                errors.Add($"{step.Id}: artifact '{name}' is not declared for outcome '{c.Outcome}'");
            foreach (var name in promised.Except(given).Order(StringComparer.Ordinal))
                errors.Add($"{step.Id}: outcome '{c.Outcome}' promises artifact '{name}', which was not produced");
        }

        return outputs;
    }

    /// <summary>The artifacts an outcome of a step promises: those declared for it, and those declared for every success.</summary>
    public static IReadOnlyList<string> Promised(Step step, string outcome) => step.Produces
        .Where(p => p.Outcome == outcome || (p.Outcome is null && step.Outcomes().Any(o => o.Name == outcome && o.Class == Model.OutcomeClass.Success)))
        .Select(p => p.Name).Distinct().ToList();

    /// <summary>Why a decision answer's artifacts are not exactly those its outcome promises, or null; an answer with none is not checked.</summary>
    public static string? SessionArtifactsError(Step step, DecisionAnswered a)
    {
        if (a.Artifacts is null)
            return null;
        var promised = step.Produces.Where(p => p.Outcome == a.Outcome || (p.Outcome is null && step.Outcomes().Any(o => o.Name == a.Outcome && o.Class == OutcomeClass.Success)))
            .Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var given = a.Artifacts.Keys.ToHashSet(StringComparer.Ordinal);
        var errors = given.Except(promised).Order(StringComparer.Ordinal).Select(n => $"artifact '{n}' is not declared for outcome '{a.Outcome}'")
            .Concat(promised.Except(given).Order(StringComparer.Ordinal).Select(n => $"outcome '{a.Outcome}' promises artifact '{n}', which was not submitted")).ToList();
        return errors.Count == 0 ? null : $"{a.StepId}: {string.Join("; ", errors)}";
    }

    /// <summary>The outcome a submission takes: the one that promises the session's files (std: <c>submitted</c>), else the first success.</summary>
    public static string SubmitOutcome(Step step)
    {
        var files = step.Decision!.Session!.Files.Select(f => f.Name).ToList();
        return step.DeclaredOutcomes.FirstOrDefault(o => Promised(step, o.Name) is { Count: > 0 } promised && files.All(promised.Contains))?.Name
               ?? step.DeclaredOutcomes.FirstOrDefault(o => o.Class == Model.OutcomeClass.Success)?.Name
               ?? step.DeclaredOutcomes.First().Name;
    }

    /// <summary>The outcome abandoning takes: the first declared one that is not a success (std: <c>abandoned</c>).</summary>
    public static string? AbandonOutcome(Step step) => step.DeclaredOutcomes.FirstOrDefault(o => o.Class != Model.OutcomeClass.Success)?.Name;
}
