using FeatureFlow.Expressions;
using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Validation;

/// <summary>The expressions of the plan and its prompts (checks 4 and 5), and the parameters none of them reads (34).</summary>
sealed class ExpressionChecks(Plan plan, LibrarySet libraries, DiagnosticBag d)
{
    static readonly IReadOnlyList<string> StepFields = ["outcome", "outputs", "artifacts", "previous", "executions"];

    static readonly IReadOnlyList<string> RunFields = ["id", "level", "repositories", "branch", "parent_branch", "tracker_issue", "parent_id"];

    static readonly IReadOnlyList<string> FindingsFields =
        ["open", "open_blocking", "open_demonstrated", "fixed", "declined", "escalated", "reraised_unchanged", "repeat_fixes"];

    readonly HashSet<string> usedParameters = [];

    // ---- Expressions and parameters (checks 4 and 5) -------------------------------------------

    public void CheckExpressions()
    {
        foreach (var expression in plan.AllExpressions)
            CheckExpression(expression);

        foreach (var step in plan.AllSteps)
        {
            var withKeys = step.With?.Keys.ToList() ?? [];
            if (step.Agent?.Task is { Reference: { } task, Unbound: false })
                CheckText(task, "tasks", step, withKeys);
            if (step.Decision?.Prompt is { Reference: { } prompt, Unbound: false })
                CheckText(prompt, "prompts", step, withKeys);
            foreach (var input in ReferenceChecks.ReferenceInputs(step).Where(i => i.Type == "prompts" && i.Ref.Reference is not null))
                CheckText(input.Ref.Reference!, "prompts", step, []);
            foreach (var route in step.Routes)
                foreach (var escalate in ReferenceChecks.Escalations(route.Target))
                    if (escalate.Prompt?.Reference is { } p)
                        CheckText(p, "prompts", step, []);
        }
    }

    void CheckText(LibraryReference reference, string type, Step step, IReadOnlyList<string> withKeys)
    {
        if (reference.Type != type || libraries.Resolve(reference) is not { } library || library.Text(type, reference.Name) is not { } text)
            return;
        var file = library.Relative(library.PathOf(type, reference.Name)!);
        foreach (var e in TemplateText.Expressions(text))
            CheckExpression(new Expression(e.Text, ExpressionUse.Text, step.Scope, new SourceLocation(file, e.Line, e.Column),
                $"{reference} text", step.Id, withKeys));
    }

    void CheckExpression(Expression e)
    {
        var result = CelExpressions.Check(e.Text, e.ExtraVariables, e.Scope.HasItem);
        var typed = TypedPaths(result.Paths, e.Scope);
        if (typed.Count > 0 && result.Ok)
            result = CelExpressions.Check(e.Text, e.ExtraVariables, e.Scope.HasItem, typed);
        foreach (var error in result.Errors)
            d.Add(Checks.Expression, $"{e.Where}: '{Short(e.Text)}' {error}", e.Location, e.StepId);
        if (result.Ok && e.Use == ExpressionUse.Guard && !result.ResultIsBoolOrDyn)
            d.Add(Checks.Expression, $"{e.Where}: guard '{Short(e.Text)}' is {result.ResultType}, not bool", e.Location, e.StepId);

        foreach (var path in result.Paths)
            CheckPath(path, e);
        foreach (var operand in result.IndexedPaths)
            CheckIndex(operand, e);
    }

    /// <summary>
    /// Index access may not stand in for a name the checks would otherwise see: <c>params['x']</c>,
    /// <c>steps['id']</c> or <c>steps.id.outputs['name']</c> are refused, so that checks 4 and 5 cover every
    /// parameter, step and output an expression reads. Indexing a value, such as
    /// <c>run.branch['acme/api']</c> or a list output, is allowed.
    /// </summary>
    void CheckIndex(IReadOnlyList<string> operand, Expression e)
    {
        var text = string.Join(".", operand);
        if (operand.Count == 1 && operand[0] is "params" or "steps" or "run" or "findings")
        {
            d.Add(Checks.Expression, $"{e.Where}: index access on {text} is not allowed; name the value ({text}.<name>)", e.Location, e.StepId);
            return;
        }

        if (operand[0] == "steps" && plan.LongestStepPrefix(operand, e.Scope) is { } resolved && operand.Count <= resolved.FieldIndex + 1
            && (operand.Count <= resolved.FieldIndex || operand[resolved.FieldIndex] is "outputs" or "artifacts"))
            d.Add(Checks.Expression, $"{e.Where}: index access on {text} is not allowed; name the value", e.Location, e.StepId);
    }

    /// <summary>
    /// The declared types of the step values an expression reads, keyed by the path as written, so that the
    /// type checker sees an output's declared type instead of the namespace's dyn.
    /// </summary>
    Dictionary<string, string> TypedPaths(IReadOnlyList<IReadOnlyList<string>> paths, Scope scope)
    {
        var typed = new Dictionary<string, string>();
        foreach (var path in paths.Where(p => p[0] == "steps"))
        {
            if (plan.LongestStepPrefix(path, scope) is not { } resolved || resolved.FieldIndex >= path.Count)
                continue;
            var (step, at) = resolved;
            var prefix = string.Join(".", path.Take(at + 1));
            switch (path[at])
            {
                case "outcome":
                    typed[prefix] = "string";
                    break;
                case "executions":
                    typed[prefix] = "number";
                    break;
                case "outputs" when at + 1 < path.Count:
                    var name = path[at + 1];
                    var type = step.Outputs.FirstOrDefault(o => o.Name == name)?.Type ?? Outputs(step)?.GetValueOrDefault(name);
                    if (type is not null)
                        typed[$"{prefix}.{name}"] = type;
                    break;
            }
        }

        return typed;
    }

    void CheckPath(IReadOnlyList<string> path, Expression e)
    {
        switch (path[0])
        {
            case "params" when path.Count > 1:
                var doc = e.Scope.DocumentScope;
                if (doc.Document.Parameter(path[1]) is null)
                    d.Add(Checks.UndeclaredParameter, $"{e.Where}: params.{path[1]} is not a declared parameter of {doc.Document.Name}", e.Location, e.StepId);
                else
                    usedParameters.Add($"{doc.Id}|{path[1]}");
                break;
            case "run" when path.Count > 1 && !RunFields.Contains(path[1]):
                d.Add(Checks.Expression, $"{e.Where}: run.{path[1]} is not a run value ({string.Join(", ", RunFields)})", e.Location, e.StepId);
                break;
            case "findings" when path.Count > 1 && !FindingsFields.Contains(path[1]):
                d.Add(Checks.Expression, $"{e.Where}: findings.{path[1]} is not a findings count ({string.Join(", ", FindingsFields)})", e.Location, e.StepId);
                break;
            case "steps" when path.Count > 1:
                CheckStepPath(path, e);
                break;
        }
    }

    void CheckStepPath(IReadOnlyList<string> path, Expression e)
    {
        if (plan.LongestStepPrefix(path, e.Scope) is not ({ } target, var at))
        {
            d.Add(Checks.Expression, $"{e.Where}: steps.{string.Join(".", path.Skip(1))} names no step", e.Location, e.StepId);
            return;
        }

        if (at >= path.Count)
            return;
        var field = path[at];
        if (!StepFields.Contains(field))
        {
            d.Add(Checks.Expression,
                $"{e.Where}: steps.{string.Join(".", path.Skip(1).Take(at - 1))}.{field} is not a step value ({string.Join(", ", StepFields)})", e.Location,
                e.StepId);
            return;
        }

        if (at + 1 >= path.Count)
            return;
        var name = path[at + 1];
        if (field == "outputs" && Outputs(target) is { } outputs && !outputs.ContainsKey(name))
            d.Add(Checks.Expression, $"{e.Where}: step {target.Id} has no output '{name}' ({string.Join(", ", outputs.Keys.Order())})", e.Location, e.StepId);
        if (field == "artifacts" && !target.Produces.Any(p => p.Name == name))
            d.Add(Checks.Expression, $"{e.Where}: step {target.Id} produces no artifact '{name}'", e.Location, e.StepId);
    }

    /// <summary>The outputs a step publishes, by name, with their types: declared, then the engine's; null when any name may be published.</summary>
    static Dictionary<string, string>? Outputs(Step step)
    {
        IEnumerable<ActionOutput>? engine = step.Form switch
        {
            StepForm.Agent => Actions.AgentEngineOutputs,
            StepForm.Decision => [],
            StepForm.Action => step.Descriptor?.Outputs,
            _ => null,
        };
        if (engine is null)
            return null;
        var outputs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, type) in step.Outputs.Select(o => (o.Name, o.Type)).Concat(engine.Select(o => (o.Name, o.Type))))
            outputs.TryAdd(name, type);
        return outputs;
    }

    static string Short(string text) => text.Length > 80 ? text[..77] + "..." : text;

    // ---- Unused parameters (check 34) ----------------------------------------------------------

    public void CheckUnusedParameters()
    {
        // CheckExpressions has recorded every params.<name> an expression or task text reads.
        foreach (var p in plan.SubstitutedParameters)
            usedParameters.Add(p);
        // A child run takes its parent's value for each parameter its template declares.
        foreach (var step in plan.AllSteps)
        {
            var child = step.Descriptor?.Handling switch
            {
                ActionHandling.ChildRun => step.With,
                ActionHandling.Expand => (step.With?["step"] as YMap)?["with"] as YMap,
                _ => null,
            };
            foreach (var name in libraries.ParametersOf(child?["template"].ScalarText()))
                usedParameters.Add($"{plan.Root.Id}|{name}");
        }

        foreach (var p in plan.Document.Parameters)
            if (!usedParameters.Contains($"{plan.Root.Id}|{p.Name}"))
                d.Add(Checks.UnusedParameter, $"parameter '{p.Name}' is declared but never used", p.Location);
    }
}
