using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Interpreter;

/// <summary>An outcome a step may report, with its class name (<c>success</c>, <c>failure</c>, <c>blocked</c>, <c>~</c>).</summary>
public sealed record OutcomeFact(string Name, string Class);

/// <summary>An artifact a step promises: for one outcome, or for every success when <see cref="Outcome"/> is null; with its declared type.</summary>
public sealed record ArtifactPromise(string? Outcome, string Name, string? Type);

/// <summary>
/// What a step must report: its outcomes, the outputs it publishes with their types
/// and zero values, the artifacts it promises, and the outputs it reports itself.
/// </summary>
public sealed record StepContractFacts(
    IReadOnlyList<OutcomeFact> Outcomes,
    IReadOnlyDictionary<string, string> OutputTypes,
    IReadOnlyList<ArtifactPromise> Artifacts,
    IReadOnlyDictionary<string, object?> ZeroOutputs,
    IReadOnlyList<string> Reported);

/// <summary>
/// What a step's activity is given, from the plan and the state now: which activity, what it runs (a role or an action), its
/// inputs evaluated (prompt references rendered), its contract, its timeout, and an agent step's settings.
/// </summary>
public sealed record StepSpec(StepActivity Activity, string What, IReadOnlyDictionary<string, object?> Inputs, StepContractFacts Contract, TimeSpan? Timeout,
    AgentStepSettings? Agent);

/// <summary>
/// What a child run starts with: its workflow id (its run id), template, parameters as JSON text, the
/// repositories it is given, its tracker issue, this run's artifacts as they are now, as its parent's and its root's, and this
/// run's rendered run context, which the child's agents read first.
/// </summary>
public sealed record ChildSpec(
    string WorkflowId,
    string Template,
    IReadOnlyDictionary<string, string> Parameters,
    IReadOnlyList<string> Repositories,
    string? TrackerIssue,
    IReadOnlyDictionary<string, string> ParentArtifacts,
    IReadOnlyDictionary<string, string>? RootArtifacts,
    string? ParentContext = null);

/// <summary>
/// What the shell gives a step's activity, an engine action or a child run: its inputs evaluated, its task and prompts rendered,
/// and what it knows of the run. Workflow code holds the library, so tasks render here.
/// </summary>
internal sealed class StepSpecs(RunData run, Waits waits, ArtifactLookup lookup, PlanPatches patches, Evaluator evaluator)
{
    /// <summary>
    /// A step's inputs at step start, evaluated, or why it cannot start: they cannot be evaluated, or an action's do not
    /// satisfy its contract (check 31). Every action takes this path, whoever carries it out: <see cref="StepSpec"/> for the
    /// engine's actions and <c>plan.expand</c>, <see cref="ChildSpec"/> for <c>run.child</c>.
    /// </summary>
    (Dictionary<string, object?>? Inputs, string? Error) StartInputs(Step step)
    {
        Dictionary<string, object?> inputs;
        try
        {
            inputs = ResolveInputs(step.Id);
        }
        catch (EvaluationException e)
        {
            return (null, "its inputs cannot be evaluated: " + e.Message);
        }

        if (step.Descriptor?.InputErrors(inputs) is { Count: > 0 } errors)
            return (null, $"check 31 ({Checks.Title(Checks.StepInputs)}): {string.Join("; ", errors)}");
        return (inputs, null);
    }

    /// <summary>
    /// What a step's activity is given, or why it cannot start: its inputs cannot be evaluated or do not satisfy its action's
    /// contract (check 31), it consumes an artifact that does not exist (check 32, when <paramref name="atStart"/>), or a prompt
    /// or task it names cannot be rendered. A session's pre-submit check is given the same, without check 32, so it stands for
    /// the step.
    /// </summary>
    public (StepSpec? Spec, string? Error) StepSpec(string stepId, bool atStart = true)
    {
        var step = run.StepById(stepId) ?? throw new EvaluationException($"{stepId} is not a step of plan revision {run.State.Revision}");
        var (resolved, inputError) = StartInputs(step);
        if (inputError is not null)
            return (null, inputError);
        var inputs = resolved!;

        if (atStart && lookup.MissingConsumed(stepId) is { } missing)
            return (null, missing);

        AgentStepSettings? agent = null;
        if (step.Form == StepForm.Action)
        {
            try
            {
                foreach (var name in step.Descriptor?.ReferenceInputs ?? [])
                    if (inputs.GetValueOrDefault(name) is string reference && RenderPrompt(stepId, reference) is { } rendered)
                        inputs[name] = rendered;
            }
            catch (EvaluationException e)
            {
                return (null, "a prompt it names cannot be rendered: " + e.Message);
            }
        }
        else
        {
            try
            {
                agent = AgentSettings(step);
            }
            catch (EvaluationException e)
            {
                return (null, "its task cannot be rendered: " + e.Message);
            }
        }

        var activity = ActivityOf(step);
        return (new StepSpec(activity, step.Form == StepForm.Agent ? step.Agent!.Role?.Text ?? "" : step.Action!, inputs, StepContracts.Contract(step),
            Durations.Parse(step.Limits?.Timeout), agent), null);
    }

    AgentStepSettings AgentSettings(Step step)
    {
        var agent = step.Agent!;
        var role = agent.Role?.Reference is { } roleRef ? run.Libraries?.Resolve(roleRef)?.Role(roleRef.Name) : null;
        var (taskText, taskLibrary) = RenderTask(step.Id);
        var limits = step.Limits;
        var consumed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in lookup.Consumed(step.Id))
            if (c.LedgerView)
                // The ledger changes outside the run's artifacts: the agent worker stages its view when the step starts.
                consumed[c.Key] = Validation.PlanValidator.FindingsLedger;
            else if (c.Reference is { } reference)
                consumed.TryAdd(c.Key, reference);
        return new AgentStepSettings(
            agent.WriteAccess ?? role?.WriteAccess ?? "none",
            role?.Tools ?? ["read", "search"],
            taskText,
            taskLibrary,
            agent.Skills.Select(s => s.Reference?.ToString()).OfType<string>().ToList(),
            new AgentStepLimits(
                (int)(limits?.CorrectionTurns ?? 2),
                (int)(limits?.QuestionsMax ?? (limits?.QuestionsTimeout is not null ? 3 : 0)),
                Durations.Parse(limits?.QuestionsTimeout) ?? AgentStepLimits.DefaultQuestionsTimeout),
            agent.Push,
            run.Plan.Document.Level ?? "run",
            consumed,
            agent.Role?.Reference?.Name,
            agent.Context == "none" ? null : RunContext(),
            CausesOf(step.Id),
            agent.Planning is { } planning ? new PlanningGrant(planning.Targets, patches.WhyApprove() is not null) : null);
    }

    /// <summary>Whether a running step's action waits on the outside world between reads, so a hand-over or a wake interrupts it.</summary>
    public bool WaitsBetweenReads(string stepId) => run.StepById(stepId)?.Descriptor?.WaitsBetweenReads == true;

    /// <summary>Whether an outcome of a step is a success.</summary>
    public bool IsSuccess(string stepId, string outcome) =>
        run.StepById(stepId)?.Outcomes().FirstOrDefault(o => o.Name == outcome)?.Class == OutcomeClass.Success;

    /// <summary>The steps that have run at least once, by id: where a <c>clean_up</c> reset looks for the step's starting point.</summary>
    public IReadOnlyList<string> StepsRun() => run.State.Steps.Where(kv => kv.Value.Executions > 0).Select(kv => kv.Key).Order(StringComparer.Ordinal).ToList();

    static StepActivity ActivityOf(Step step) => step switch
    {
        { Form: StepForm.Agent } => StepActivity.Agent,
        { Descriptor.Handling: ActionHandling.Expand } => StepActivity.Expand,
        _ => StepActivity.Engine,
    };

    /// <summary>
    /// A step's <c>with</c> inputs as plain values, each <c>{ expr: }</c> evaluated now. Throws
    /// <see cref="EvaluationException"/> when one cannot be evaluated; the shell then reports
    /// <see cref="StepCannotAnswer"/>.
    /// </summary>
    public Dictionary<string, object?> ResolveInputs(string stepId)
    {
        var step = run.StepById(stepId) ?? throw new EvaluationException($"{stepId} is not a step of plan revision {run.State.Revision}");
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (step.With is null)
            return result;
        var cache = new Dictionary<string, long>(StringComparer.Ordinal);
        long ReadFindings(string name)
        {
            if (!cache.TryGetValue(name, out var value))
                cache[name] = value = run.ReadFindings(name);
            return value;
        }

        foreach (var (key, node) in step.With.Entries)
            result[key.Text] = Resolve(node, step, $"with.{key.Text}", ReadFindings);
        return result;
    }

    public object? Resolve(YNode node, Step step, string where, Func<string, long> findings)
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

    /// <summary>The repository a step names in its <c>repository</c> field, evaluated; null when it names none.</summary>
    public string? ResolveRepository(string stepId)
    {
        var step = run.StepById(stepId) ?? throw new EvaluationException($"{stepId} is not a step of plan revision {run.State.Revision}");
        return step.Repository is { } node ? Resolve(node, step, "repository", run.ReadFindings) as string : null;
    }

    bool renderingBranch;

    /// <summary>
    /// The run's work branch: the template's <c>metadata.branch_pattern</c> rendered with
    /// <c>params</c> and <c>run</c>, else <c>ff/&lt;level&gt;/&lt;run id&gt;</c>. The same in every repository of the run. A
    /// restarted run's is the ended run's.
    /// </summary>
    public string WorkBranch()
    {
        if (run.Info.WorkBranch is { } given)
            return given;
        var level = run.Plan.Document.Level ?? "run";
        var fallback = $"ff/{level}/{run.Info.Id}";
        if (run.Plan.Document.BranchPattern is not { } pattern || renderingBranch)
            return fallback;
        renderingBranch = true;
        try
        {
            return Render(pattern, run.Plan.Root, null, run.Plan.Document.BranchPatternLocation, "metadata.branch_pattern", null);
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

    /// <summary>
    /// A prompt that an action input names by reference, such as <c>scm.pull_request</c>'s <c>body</c>, rendered like a
    /// task. Null when <paramref name="value"/> is not a prompt reference the run's libraries hold.
    /// </summary>
    public string? RenderPrompt(string stepId, string value)
    {
        var step = run.StepById(stepId) ?? throw new EvaluationException($"{stepId} is not a step of plan revision {run.State.Revision}");
        if (LibraryReference.TryParse(value) is not { Type: "prompts" } reference || run.Libraries?.Resolve(reference) is not { } library
            || library.Text("prompts", reference.Name) is not { } text)
            return null;
        return Render(text, step.Scope, step.Id, null, $"{reference} text", ResolveInputs(stepId));
    }

    /// <summary>
    /// An agent step's task, rendered: each <c>{{ expr }}</c> evaluated with the step's
    /// <c>with</c> values and <c>params</c>, <c>run</c> and <c>steps</c>. Null when the step names no task. A string
    /// renders as itself; other values as JSON.
    /// </summary>
    public (string? Text, string? Library) RenderTask(string stepId)
    {
        var step = run.StepById(stepId) ?? throw new EvaluationException($"{stepId} is not a step of plan revision {run.State.Revision}");
        if (step.Agent?.Task is not { Reference: { } reference, Unbound: false } || run.Libraries?.Resolve(reference) is not { } library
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
            var expression = new Expression(
                text[(start + 2)..end].Trim(), ExpressionUse.Text, scope, location ?? new SourceLocation(where, 0, 0), where, stepId,
                with?.Keys.ToList());
            var value = evaluator.Evaluate(expression, run.ReadFindings, with);
            output.Append(value as string ?? (value is null ? "" : YamlWriter.WritePlain(value)));
            at = end + 2;
        }
    }

    /// <summary>The run context the next agent reads, rendered now, with the parent's first; null when empty.</summary>
    public string? RunContext() => RunContexts.Render(run.State.Context.Where(e => e.Kind != ContextKinds.Instruction).ToList(), run.Info.ParentContext);

    /// <summary>
    /// The retry causes addressed to a step's current execution, rendered, then a person's instructions for it
    /// (<see cref="RunContexts.RenderInstructions"/>): those added since its last execution that ended with a success-class
    /// outcome, so each outlasts a failed attempt until the step succeeds. An instruction given while an execution runs is
    /// for the next, which is the first to read it. They are the step's own, so a step with <c>context: none</c> reads them too.
    /// </summary>
    string? CausesOf(string stepId)
    {
        var since = run.State.Steps.GetValueOrDefault(stepId)?.LastSuccess ?? 0;
        List<ContextEntry> Since(string kind) => run.State.Context.Where(e => e.Kind == kind && e.StepId == stepId && e.Execution >= since).ToList();
        var parts = new[] { RunContexts.RenderCauses(Since(ContextKinds.RetryCause)), RunContexts.RenderInstructions(Since(ContextKinds.Instruction)) }
            .OfType<string>().ToList();
        return parts.Count == 0 ? null : string.Join("\n", parts);
    }

    /// <summary>
    /// What an engine action at <paramref name="stepId"/> knows of the run (<see cref="ScopeFacts"/>). With <paramref name="submitted"/>,
    /// as it will be once a session submits those files: the session's step holds them, and the step's own artifacts from an
    /// earlier execution are gone, since its start clears them; a pre-submit check runs on that.
    /// </summary>
    public ScopeFacts ScopeFacts(string stepId, (string SessionStepId, IReadOnlyDictionary<string, string> Artifacts)? submitted = null)
    {
        var step = run.StepById(stepId) ?? throw new EvaluationException($"{stepId} is not a step of plan revision {run.State.Revision}");
        var artifacts = new List<(HeldArtifact Artifact, long At)>();
        var pullRequests = new List<string>();
        foreach (var other in run.Plan.AllSteps.OrderBy(x => x.Id, StringComparer.Ordinal))
        {
            if (submitted is { } s && (other.Id == s.SessionStepId || other.Id == step.Id))
                continue;
            if (run.State.Steps.GetValueOrDefault(other.Id)?.Current is not { } current)
                continue;
            // A run.child step holds its child's artifacts, which are not this run's.
            foreach (var (name, reference) in current.Artifacts.Where(_ => !lookup.HoldsChildArtifacts(other.Id)).OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                var type = other.Produces.FirstOrDefault(p => p.Name == name)?.Type;
                artifacts.Add((new HeldArtifact(
                    other.Id, name, type?.Text, reference, other.Form == StepForm.Action ? other.Action : null, lookup.IsEvidence(type),
                    AnsweredBy: current.AnsweredBy), current.ArtifactsAt));
            }

            if (other.Descriptor?.OpensPullRequest == PullRequestKind.Work && current.Outputs.GetValueOrDefault("pull_request") is string pr && pr.Length > 0)
                pullRequests.Add(pr);
        }

        var consumed = new Dictionary<string, string>(StringComparer.Ordinal);
        var all = lookup.Consumed(stepId).Where(c => !c.LedgerView).ToList();
        foreach (var c in all.Where(c => c.Reference is not null))
            consumed.TryAdd(c.Key, c.Reference!);

        if (submitted is { } given)
        {
            var session = run.StepById(given.SessionStepId)!;
            foreach (var (name, reference) in given.Artifacts)
            {
                var type = session.Produces.FirstOrDefault(p => p.Name == name)?.Type;
                // Submitted now, so newer than anything the run holds.
                artifacts.Add((new HeldArtifact(session.Id, name, type?.Text, reference, null, lookup.IsEvidence(type)), long.MaxValue));
            }
        }

        // Ranked within each name, so that one name's rank does not depend on what else the run holds.
        var ranked = artifacts.GroupBy(a => a.Artifact.Name, StringComparer.Ordinal)
            .SelectMany(named => lookup.ByPrecedence(step, named, a => a.Artifact.StepId, a => a.At).Select((a, rank) => a.Artifact with { Rank = rank }))
            .ToList();
        if (submitted is not null)
            foreach (var c in step.Consumes.Where(c => c.From == "current" && !ArtifactLookup.IsLedgerView(c)))
            {
                // As LatestArtifact picks; the step's own are cleared at its start.
                if (ranked.FirstOrDefault(a => a.Name == c.Name) is { } latest)
                    consumed[ArtifactLookup.ConsumedKey(c)] = latest.Reference;
                else
                    consumed.Remove(ArtifactLookup.ConsumedKey(c));
            }

        string? repository;
        try
        {
            repository = ResolveRepository(stepId);
        }
        catch (EvaluationException)
        {
            // A run with no repositories: the action says so if it needs one.
            repository = null;
        }

        var gateState = waits.ActionDecisionState(stepId);
        var held = ranked.OrderBy(a => a.StepId, StringComparer.Ordinal).ThenBy(a => a.Name, StringComparer.Ordinal).ToList();
        return new ScopeFacts(held, pullRequests, repository, WorkBranch(), consumed, all.Select(c => c.Key).Distinct().ToList(),
            gateState is null ? null : waits.ActionDecisionTypeOf(stepId), gateState, waits.ActionDecisionActor(stepId));
    }

    /// <summary>
    /// What the child of a <c>run.child</c> step's execution starts with, evaluated now, or why it cannot start: the step's
    /// inputs cannot be evaluated or do not satisfy <c>run.child</c>'s contract (check 31, as for every action), or it names a
    /// repository that is not this run's (check 40). Every child start passes here, whatever wrote its step.
    /// </summary>
    public (ChildSpec? Spec, string? Error) ChildSpec(string stepId, int execution)
    {
        var step = run.StepById(stepId) ?? throw new EvaluationException($"{stepId} is not a step of plan revision {run.State.Revision}");
        var (inputs, error) = StartInputs(step);
        if (inputs is null)
            return (null, error);
        var named = (inputs.GetValueOrDefault("repositories") as IEnumerable<object?> ?? run.Info.Repositories).Select(r => r?.ToString() ?? "").ToList();
        if (named.Select(r => RepositoryNames.Refusal(r, run.Info.Repositories)).FirstOrDefault(r => r is not null) is { } foreign)
            return (null, $"check {Checks.ChildRepositories} ({Checks.Title(Checks.ChildRepositories)}): the child {foreign}");
        var template = inputs.GetValueOrDefault("template") as string ?? "";
        var given = inputs.GetValueOrDefault("parameters") as IReadOnlyDictionary<string, object?> ?? new Dictionary<string, object?>();
        // The child gets the parent's resolved parameters for names it declares, and the parent's artifacts as they are now.
        var parameters = ChildParameters(template, given)
            .Where(kv => kv.Value is not null)
            .ToDictionary(kv => kv.Key, kv => YamlWriter.WritePlain(kv.Value));
        var artifacts = lookup.RunArtifacts(stepId);
        var repositories = named.Select(r => RepositoryNames.As(r, run.Info.Repositories)).ToList();
        return (new ChildSpec($"{run.Info.Id}.{stepId}.{execution}", template, parameters, repositories, inputs.GetValueOrDefault("tracker_issue") as string,
            artifacts, run.Info.ParentId is null ? artifacts : run.Info.RootArtifacts, RunContext()), null);
    }

    /// <summary>
    /// The parameters a child run starts with: this run's resolved parameters for the names the
    /// child's template declares, then <paramref name="given"/>, the <c>run.child</c> step's <c>with.parameters</c>, which
    /// take precedence. A parameter of this run that has no value is not passed, so the child's own default applies.
    /// </summary>
    public Dictionary<string, object?> ChildParameters(string template, IReadOnlyDictionary<string, object?> given)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        var declared = run.Libraries?.ParametersOf(template) ?? [];
        foreach (var name in declared.Where(n => !given.ContainsKey(n) && run.Plan.Document.Parameter(n) is not null))
        {
            try
            {
                if (evaluator.Parameter(run.Plan.Root, name, run.ReadFindings) is { } value)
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
}
