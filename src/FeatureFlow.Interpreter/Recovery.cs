using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Interpreter;

/// <summary>
/// Answers to interventions (docs/01 section 7.2), aborting a run, a step that cannot answer, and the values a
/// shell needs to carry out a step: its evaluated inputs, and a child run's outcome.
/// </summary>
public sealed partial class RunCore
{
    /// <summary>Statuses a person may end a run with. <c>completed</c> is not one: only an end route completes a run (F9).</summary>
    public static readonly IReadOnlyList<RunStatus> EndableStatuses = [RunStatus.Failed, RunStatus.Rejected, RunStatus.Partial, RunStatus.Aborted];

    Refused? RecoveryError(InterventionAnswered i, out OpenWait? wait)
    {
        wait = State.Waits.FirstOrDefault(w => w.Id == i.WaitId && w.Kind is WaitKind.Intervention or WaitKind.Breakpoint);
        if (wait is null)
            return $"no intervention or breakpoint is open as {i.WaitId}";
        var action = i.Action;
        switch (action.Kind)
        {
            case RecoveryKind.Continue when wait.Kind != WaitKind.Breakpoint:
                return $"{i.WaitId} is an intervention; continue answers a breakpoint";
            case RecoveryKind.Retry or RecoveryKind.Continue:
                return StepById(wait.StepId) is null ? $"{wait.StepId} is not a step of plan revision {State.Revision}; go to another step" : null;
            case RecoveryKind.GrantAttempts:
                if (StepById(wait.StepId) is null)
                    return $"{wait.StepId} is not a step of plan revision {State.Revision}";
                // A grant at a step that uses no attempts (a decision, a join) raises the run ceiling alone.
                return GrantError(StepById(wait.StepId)!.ConsumesAttempts ? wait.StepId : null, action.Attempts, action.BeyondHardCeiling, action.Reason);
            case RecoveryKind.GoTo:
                if (action.StepId is null || FindIn(action.StepId) is not { } target)
                    return $"go to: '{action.StepId}' is not a step of plan revision {State.Revision}";
                return action.CleanUp && StepById(target)?.Form == StepForm.Decision
                    ? $"go to: {target} is a decision, which touches no repository; clean_up resets to where a step started, so go to the step after it"
                    : Unconfirmed($"go to {target}", new([.. Bypassed([wait.StepId], target)], []), new(action.Skips ?? [], []), action.Reason);
            case RecoveryKind.Replan:
                if (action.StepId is null || FindIn(action.StepId) is not { } id)
                    return $"re-plan: '{action.StepId}' is not a step of plan revision {State.Revision}";
                return StepById(id)?.Agent?.Planning is null
                    ? $"re-plan: {id} is not an agent step with planning authority"
                    : Unconfirmed($"re-plan from {id}", new([.. Bypassed([wait.StepId], id)], []), new(action.Skips ?? [], []), action.Reason);
            case RecoveryKind.End:
                return action.Status is { } status && EndableStatuses.Contains(status)
                    ? null
                    : $"end: the status must be one of {string.Join(", ", EndableStatuses.Select(s => s.Name()))}";
            default:
                return $"unknown recovery action {action.Kind}";
        }
    }

    /// <summary>
    /// The protected steps a move to <paramref name="target"/> leaves unrun: a skip of each, which needs <c>skip_protected</c>.
    /// <paramref name="stopped"/> are the positions the run leaves: the answered wait's step at an intervention, every position
    /// for a go to on a live run.
    /// </summary>
    IEnumerable<string> Bypassed(IReadOnlyCollection<string> stopped, string target)
    {
        var before = Positions();
        var after = before.Where(id => !stopped.Contains(id)).Append(target).ToList();
        return StillToRun(Plan, before).Except(StillToRun(Plan, after));
    }

    /// <summary>
    /// Why an action that would leave protected steps unrun or cancel work is refused, or null: the person has not confirmed
    /// all of its <paramref name="impact"/>, or gave no reason. The impact is worked out now, so if the run has moved on since
    /// the person was asked, they are asked again rather than the action doing more than they confirmed.
    /// </summary>
    static Refused? Unconfirmed(string action, Impact impact, Impact? confirmed, string? reason)
    {
        if (impact.Skips.Count == 0 && impact.Cancels.Count == 0)
            return null;
        var (skips, cancels) = (string.Join(", ", impact.Skips), string.Join(", ", impact.Cancels));
        string Both(string skipping, string cancelling) => string.Join(" and ", new[] { skips.Length > 0 ? skipping : "", cancels.Length > 0 ? cancelling : "" }.Where(x => x.Length > 0));
        var does = $"{action} would {Both($"leave protected step{(impact.Skips.Count > 1 ? "s" : "")} {skips} unrun", $"cancel {cancels}")}";
        if (impact.Skips.Except(confirmed?.Skips ?? []).Any() || impact.Cancels.Except(confirmed?.Cancels ?? []).Any())
            return new Refused($"{does}: confirm it with {Both($"skips={skips} (needs {Model.Overrides.SkipProtected})", $"cancels={cancels}")}", impact);
        return string.IsNullOrWhiteSpace(reason) ? new Refused($"{does}: it needs a reason", impact) : null;
    }

    /// <summary>
    /// Notes on the timeline each protected step a move leaves unrun, as the person confirmed, and returns them. A move that
    /// needed no confirming (a restart at the first step) skips none.
    /// </summary>
    List<string> PassOver(IReadOnlyCollection<string> stopped, string target, IReadOnlyList<string>? confirmed)
    {
        var skipped = Bypassed(stopped, target).Intersect(confirmed ?? []).ToList();
        foreach (var id in skipped)
            Trace("passed_over", id, $"the run went on to {target}");
        return skipped;
    }

    ApplyResult Recover(InterventionAnswered i)
    {
        if (RecoveryError(i, out var wait) is { } error)
            return ApplyResult.Refused(error.Error);
        var action = i.Action;
        if (action.Kind is RecoveryKind.GoTo or RecoveryKind.Replan)
            PassOver([wait!.StepId], FindIn(action.StepId!)!, action.Skips);
        RemoveWait(wait!, WaitEnds.Answered);
        Trace("recovered", wait!.StepId, action.Kind switch
        {
            RecoveryKind.GoTo or RecoveryKind.Replan => $"{action.Kind.ToString().ToLowerInvariant()} {action.StepId}{(action.CleanUp ? " (clean_up)" : "")}",
            RecoveryKind.GrantAttempts => $"grant {action.Attempts} attempt(s)",
            RecoveryKind.End => $"end {action.Status!.Value.Name()}",
            RecoveryKind.Continue => "continue",
            _ => "retry",
        });
        // At a breakpoint the paused step starts as it was entered, past its breakpoint this once.
        var resume = wait.Kind == WaitKind.Breakpoint ? new Entry(wait.StepId, wait.CleanUp, PastBreakpoint: true) : new Entry(wait.StepId, false);
        switch (action.Kind)
        {
            case RecoveryKind.Retry or RecoveryKind.Continue:
                State.Pending.Add(resume);
                break;
            case RecoveryKind.GrantAttempts:
                Grant(StepById(wait.StepId)!.ConsumesAttempts ? wait.StepId : null, action.Attempts);
                State.Pending.Add(resume);
                break;
            case RecoveryKind.GoTo or RecoveryKind.Replan:
                State.Pending.Add(new Entry(FindIn(action.StepId!)!, action.CleanUp));
                break;
            case RecoveryKind.End:
                End(action.Status!.Value, wait.StepId, "ended by a person at an intervention");
                break;
        }

        return ApplyResult.Ok;
    }

    ApplyResult Abort(RunAborted a)
    {
        End(RunStatus.Aborted, "", "aborted: " + a.Reason);
        return ApplyResult.Ok;
    }

    ApplyResult CannotAnswer(StepCannotAnswer s)
    {
        if (StepById(s.StepId) is null || !State.InFlight.Contains(s.StepId))
            return ApplyResult.Refused($"{s.StepId} is not running");
        LeaveInFlight(s.StepId);
        CloseActionDecision(s.StepId, null);
        Intervene(s.StepId, null, s.Reason);
        return ApplyResult.Ok;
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

    /// <summary>A <c>run.child</c> step's outcome from the child's run status (docs/03 section 9.3).</summary>
    public static string ChildOutcome(RunStatus status) => status switch
    {
        RunStatus.Completed => "completed",
        RunStatus.Partial => "partial",
        RunStatus.Rejected => "rejected",
        _ => "failed",
    };

    /// <summary>
    /// The parameters a child run starts with (docs/03 section 6.2): this run's resolved parameters for the names the
    /// child's template declares, then <paramref name="given"/>, the <c>run.child</c> step's <c>with.parameters</c>, which
    /// take precedence. A parameter of this run that has no value is not passed, so the child's own default applies.
    /// </summary>
    public Dictionary<string, object?> ChildParameters(string template, IReadOnlyDictionary<string, object?> given)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        var declared = libraries?.ParametersOf(template) ?? [];
        long ReadFindings(string name) => Findings?.Read(name) ?? State.Findings.GetValueOrDefault(name);
        foreach (var name in declared.Where(n => !given.ContainsKey(n) && Plan.Document.Parameter(n) is not null))
        {
            try
            {
                if (evaluator.Parameter(Plan.Root, name, ReadFindings) is { } value)
                    result[name] = value;
            }
            catch (EvaluationException)
            {
                // Unbound here: the child's own default, or its run start check (18), decides.
            }
        }

        foreach (var (name, value) in given)
            result[name] = value;
        return result;
    }

    /// <summary>
    /// A step's <c>with</c> inputs as plain values, each <c>{ expr: }</c> evaluated now. Throws
    /// <see cref="EvaluationException"/> when one cannot be evaluated; the shell then reports
    /// <see cref="StepCannotAnswer"/>.
    /// </summary>
    public Dictionary<string, object?> ResolveInputs(string stepId)
    {
        var step = StepById(stepId) ?? throw new EvaluationException($"{stepId} is not a step of plan revision {State.Revision}");
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (step.With is null)
            return result;
        var cache = new Dictionary<string, long>(StringComparer.Ordinal);
        long ReadFindings(string name)
        {
            if (!cache.TryGetValue(name, out var value))
                cache[name] = value = Findings?.Read(name) ?? State.Findings.GetValueOrDefault(name);
            return value;
        }

        foreach (var (key, node) in step.With.Entries)
            result[key.Text] = Resolve(node, step, $"with.{key.Text}", ReadFindings);
        return result;
    }

    object? Resolve(YNode node, Step step, string where, Func<string, long> findings)
    {
        if (node.IsSingleKeyMap("expr", out var text) && text is YScalar s)
            return evaluator.Evaluate(new Expression(s.Text, ExpressionUse.Value, step.Scope, s.Location, where, step.Id), findings);
        return node switch
        {
            YMap m => m.Entries.ToDictionary(e => e.Key.Text, e => Resolve(e.Value, step, $"{where}.{e.Key.Text}", findings)),
            YSeq q => q.Items.Select((x, k) => Resolve(x, step, $"{where}[{k}]", findings)).ToList(),
            YUnbound u => throw new EvaluationException($"{where}: parameter '{u.Parameter}' is unbound"),
            _ => node.ToPlain(),
        };
    }

    bool renderingBranch;

    /// <summary>
    /// The run's work branch (docs/03 section 1, LOG 44): the template's <c>metadata.branch_pattern</c> rendered with
    /// <c>params</c> and <c>run</c>, else <c>ff/&lt;level&gt;/&lt;run id&gt;</c>. The same in every repository of the run. A
    /// restarted run's is the ended run's.
    /// </summary>
    public string WorkBranch()
    {
        if (Run.WorkBranch is { } given)
            return given;
        var level = Plan.Document.Level ?? "run";
        var fallback = $"ff/{level}/{Run.Id}";
        if (Plan.Document.BranchPattern is not { } pattern || renderingBranch)
            return fallback;
        renderingBranch = true;
        try
        {
            return Render(pattern, Plan.Root, null, Plan.Document.BranchPatternLocation, "metadata.branch_pattern", null);
        }
        catch (EvaluationException)
        {
            return fallback;
        }
        finally
        {
            renderingBranch = false;
        }
    }

    /// <summary>The repository a step names in its <c>repository</c> field, evaluated; null when it names none.</summary>
    public string? ResolveRepository(string stepId)
    {
        var step = StepById(stepId) ?? throw new EvaluationException($"{stepId} is not a step of plan revision {State.Revision}");
        return step.Repository is { } node ? Resolve(node, step, "repository", name => Findings?.Read(name) ?? State.Findings.GetValueOrDefault(name)) as string : null;
    }

    /// <summary>
    /// A prompt that an action input names by reference, such as <c>scm.pull_request</c>'s <c>body</c>, rendered like a
    /// task (docs/03 section 6.3). Null when <paramref name="value"/> is not a prompt reference the run's libraries hold.
    /// </summary>
    public string? RenderPrompt(string stepId, string value)
    {
        var step = StepById(stepId) ?? throw new EvaluationException($"{stepId} is not a step of plan revision {State.Revision}");
        if (LibraryReference.TryParse(value) is not { Type: "prompts" } reference || libraries?.Resolve(reference) is not { } library
            || library.Text("prompts", reference.Name) is not { } text)
            return null;
        return Render(text, step.Scope, step.Id, null, $"{reference} text", ResolveInputs(stepId));
    }

    /// <summary>
    /// An agent step's task, rendered (docs/03 section 6.3): each <c>{{ expr }}</c> evaluated with the step's
    /// <c>with</c> values and <c>params</c>, <c>run</c> and <c>steps</c>. Null when the step names no task. A string
    /// renders as itself; other values as JSON.
    /// </summary>
    public (string? Text, string? Library) RenderTask(string stepId)
    {
        var step = StepById(stepId) ?? throw new EvaluationException($"{stepId} is not a step of plan revision {State.Revision}");
        if (step.Agent?.Task is not { Reference: { } reference, Unbound: false } || libraries?.Resolve(reference) is not { } library
            || library.Text("tasks", reference.Name) is not { } text)
            return (null, null);
        var inputs = ResolveInputs(stepId);
        return (Render(text, step.Scope, step.Id, null, $"{reference} text", inputs), library.Name);
    }

    string Render(string text, Scope scope, string? stepId, SourceLocation? location, string where, IReadOnlyDictionary<string, object?>? with)
    {
        var output = new System.Text.StringBuilder();
        var at = 0;
        while (true)
        {
            var start = text.IndexOf("{{", at, StringComparison.Ordinal);
            var end = start < 0 ? -1 : text.IndexOf("}}", start + 2, StringComparison.Ordinal);
            if (start < 0 || end < 0)
            {
                output.Append(text, at, text.Length - at);
                return output.ToString();
            }

            output.Append(text, at, start - at);
            var expression = new Expression(text[(start + 2)..end].Trim(), ExpressionUse.Text, scope, location ?? new SourceLocation(where, 0, 0), where, stepId,
                with?.Keys.ToList());
            var value = evaluator.Evaluate(expression, name => Findings?.Read(name) ?? State.Findings.GetValueOrDefault(name), with);
            output.Append(value as string ?? (value is null ? "" : YamlWriter.WritePlain(value)));
            at = end + 2;
        }
    }
}
