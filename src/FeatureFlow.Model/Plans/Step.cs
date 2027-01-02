using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Model.Plans;

public enum StepForm
{
    Agent,
    Decision,
    Action,
    Parallel,
    Chain,
}

public enum ExpressionUse
{
    Guard,
    Value,
    Items,
    Text,
}

/// <summary>
/// A CEL expression found in a plan, with the scope it is evaluated in. <see cref="ExtraVariables"/> are the
/// <c>with</c> keys a task or prompt is rendered with.
/// </summary>
public sealed record Expression(
    string Text,
    ExpressionUse Use,
    Scope Scope,
    SourceLocation Location,
    string Where,
    string? StepId = null,
    IReadOnlyList<string>? ExtraVariables = null);

public abstract record RouteTarget(SourceLocation Location);

public sealed record ToStep(string Id, bool CleanUp, SourceLocation Location) : RouteTarget(Location);

public sealed record EndRun(string Status, SourceLocation Location) : RouteTarget(Location);

public sealed record Escalate(string? DecisionType, ItemRef? Prompt, SourceLocation Location) : RouteTarget(Location);

public sealed record ExitFragment(string Exit, SourceLocation Location) : RouteTarget(Location);

public sealed record GuardEntry(Expression? When, RouteTarget Target);

public sealed record Guarded(IReadOnlyList<GuardEntry> Entries, SourceLocation Location) : RouteTarget(Location);

/// <summary>A route as written: an outcome and its target, in the scope it was written in.</summary>
public sealed record RouteSpec(string Outcome, RouteTarget Target, Scope Scope, SourceLocation Location);

public abstract record Resolved;

public sealed record ResolvedStep(string StepId, bool CleanUp) : Resolved;

public sealed record ResolvedEnd(string Status) : Resolved;

public sealed record ResolvedEscalate(string? DecisionType, ItemRef? Prompt) : Resolved;

/// <summary>
/// The end of a branch: the outcome's class is reported to the join. <see cref="Class"/>
/// is set when the branch ends by a fragment's exit, whose class is the one reported; otherwise the outcome's
/// own class is.
/// </summary>
public sealed record ResolvedBranchEnd(string ContainerId, OutcomeClass? Class = null) : Resolved;

/// <summary>Leaving a fragment validated on its own, where no caller routes the exit.</summary>
public sealed record ResolvedExit(string Exit) : Resolved;

public sealed record ResolvedGuarded(IReadOnlyList<(Expression? When, Resolved Target)> Entries) : Resolved;

public enum RouteSource
{
    Step,
    ByOutcome,
    ByClass,
    Next,
    EngineDefault,
}

/// <summary>The route an outcome takes after defaults are applied.</summary>
public sealed record ResolvedRoute(string Outcome, OutcomeClass Class, Resolved Target, RouteSource Source);

public sealed record AgentSpec(
    ItemRef? Role,
    ItemRef? Task,
    IReadOnlyList<ItemRef> Skills,
    string? WriteAccess,
    string Context,
    PlanningSpec? Planning,
    bool Push,
    SourceLocation? ToolsLocation);

public sealed record PlanningSpec(IReadOnlyList<string> Targets, IReadOnlyList<ItemRef> Templates);

/// <summary>
/// An agent step's planning authority as its activity and sandbox see it (from <see cref="PlanningSpec"/>): the plans it may
/// propose a patch to (<c>self</c>, <c>parent</c>), and whether a person approves every change to its own run's plan. Null when the step has no
/// <c>planning</c>. Here rather than with the activity records because the interpreter and the providers both carry it.
/// </summary>
public sealed record PlanningGrant(IReadOnlyList<string> Targets, bool Approval);

/// <summary>
/// What an agent step's <c>report</c> and <c>ask_human</c> tools enforce, defaults applied (from <see cref="Limits"/>): part of
/// <see cref="AgentStepSettings"/>, and kept in the step's record for the endpoint that serves the tools.
/// </summary>
public sealed record AgentStepLimits(int CorrectionTurns, int QuestionsMax, TimeSpan QuestionsTimeout)
{
    /// <summary><c>questions.timeout</c> when a step sets none: long enough for a question left overnight.</summary>
    public static readonly TimeSpan DefaultQuestionsTimeout = TimeSpan.FromHours(24);
}

/// <summary>
/// An agent step's settings, resolved from the plan by the interpreter and given as they are to the
/// step's activity: the role's write access and tool classes, the rendered task and its library, skills, limits, push setting,
/// the run's level, the artifacts it consumes by key (the findings ledger by its view name), the role's name, which the run's
/// <c>role_mapping</c> maps to a runtime, and the run context rendered for it, null with
/// <c>context: none</c> or when the run has none; and why this execution runs again, null when nothing sent it back, whatever
/// its context. Here, as <see cref="PlanningGrant"/> is, so that no layer keeps a copy of its own: a new setting is added here
/// and read where it is used.
/// </summary>
public sealed record AgentStepSettings(
    string WriteAccess,
    IReadOnlyList<string> Tools,
    string? TaskText,
    string? TaskLibrary,
    IReadOnlyList<string> Skills,
    AgentStepLimits Limits,
    bool Push,
    string Level,
    IReadOnlyDictionary<string, string> Consumed,
    string? Role,
    string? RunContext = null,
    string? Causes = null,
    PlanningGrant? Planning = null);

public sealed record SessionFile(string Path, string Name, ItemRef? Type);

public sealed record SessionSpec(YNode? Repository, YNode? Folder, IReadOnlyList<SessionFile> Files, IReadOnlyList<string> ChecksFrom, SourceLocation Location);

public sealed record DecisionSpec(string? Type, SourceLocation TypeLocation, ItemRef? Prompt, string? Auto, SessionSpec? Session);

/// <summary>An artifact a step produces; <see cref="Outcome"/> null means every success outcome.</summary>
public sealed record ArtifactOut(string? Outcome, string Name, ItemRef? Type, SourceLocation Location);

/// <summary>An artifact a step consumes. <see cref="From"/> is current, previous, parent, root, or child:&lt;id&gt;.</summary>
public sealed record ArtifactIn(string Name, string From, bool Optional, ItemRef? Type, SourceLocation Location);

public sealed record OutputDecl(string Name, string Type, SourceLocation Location);

public sealed record Limits(long? Attempts, string? Timeout, long? CorrectionTurns, long? QuestionsMax, string? QuestionsTimeout);

public sealed record TrackerSpec(string? OnStart, IReadOnlyDictionary<string, string> On, SourceLocation Location);

public sealed class Branch
{
    public required int Index { get; init; }
    public required Scope Scope { get; init; }
    public List<Step> Steps { get; } = [];
}

public sealed class Container
{
    public required string Mode { get; init; }
    public string Join { get; init; } = "all";
    public long? MaxConcurrency { get; init; }
    public bool FromForEach { get; init; }
    public Expression? Items { get; init; }
    public bool ItemsKnown { get; init; } = true;
    public List<Branch> Branches { get; } = [];

    /// <summary>
    /// The positions of the branches the one at <paramref name="index"/> depends on; a name no branch has is refused at load.
    /// </summary>
    public IEnumerable<int> DependenciesOf(int index) =>
        Branches[index].Steps.FirstOrDefault()?.DependsOn.Select(name => Branches.FindIndex(b => b.Steps.FirstOrDefault()?.Name == name)) ?? [];
}

/// <summary>One step of an expanded plan. Ids are final: fragment and branch prefixes applied.</summary>
public sealed class Step
{
    public required string Id { get; init; }
    public required StepForm Form { get; init; }
    public required Scope Scope { get; init; }
    public required SourceLocation Location { get; init; }

    /// <summary>The step's id as written in its document, before prefixes.</summary>
    public required string LocalId { get; init; }

    public string? Name { get; set; }

    /// <summary>What the step does, for people: shown on its page, and read by nothing in the engine.</summary>
    public string? Description { get; set; }

    /// <summary>On a branch of a <c>parallel</c>: the names of the sibling branches that must succeed before it starts.</summary>
    public IReadOnlyList<string> DependsOn { get; set; } = [];

    public AgentSpec? Agent { get; set; }
    public DecisionSpec? Decision { get; set; }
    public string? Action { get; set; }
    public YMap? With { get; set; }

    /// <summary>Outcomes declared by an agent step or decision; empty for actions and containers.</summary>
    public List<Outcome> DeclaredOutcomes { get; } = [];

    public SourceLocation? OutcomesLocation { get; set; }
    public List<RouteSpec> Routes { get; } = [];
    public SourceLocation? RoutesLocation { get; set; }
    public List<ArtifactOut> Produces { get; } = [];
    public List<ArtifactIn> Consumes { get; } = [];
    public Dictionary<string, IReadOnlyList<string>> Ratifies { get; } = [];

    /// <summary>
    /// The outcome this step, a plan approval, may take without a person: the one it ratifies on. Null when it
    /// approves no plan, or takes from the person more than the choice: an interactive session, or an artifact on that outcome.
    /// </summary>
    public string? UnattendedApproval =>
        Ratifies.Count == 1 && Ratifies.Keys.Single() is var outcome && Decision is { Session: null }
            && !Produces.Any(p => p.Outcome is null || p.Outcome == outcome)
            ? outcome
            : null;

    public List<OutputDecl> Outputs { get; } = [];
    public Limits? Limits { get; set; }
    public YNode? Repository { get; set; }
    public bool Protected { get; set; }
    public TrackerSpec? Tracker { get; set; }
    public List<Expression> Expressions { get; } = [];

    public Container? Container { get; set; }

    /// <summary>The sequence the step sits in: "" for the plan's top level, or a container id and branch index.</summary>
    public string Lane { get; set; } = "";

    public int LaneIndex { get; set; }

    /// <summary>Whether this step was a branch's single step or the last of a branch.</summary>
    public bool InBranch => Scope.Kind == ScopeKind.Branch || Lane.Length > 0;

    public List<ResolvedRoute> ResolvedRoutes { get; } = [];

    /// <summary>An agent step's write access after its role is applied: the step's value, which may only tighten the role's.</summary>
    public string? EffectiveWriteAccess { get; set; }

    /// <summary>The outcomes the step can end with: declared, fixed by its action, or a join's.</summary>
    public IReadOnlyList<Outcome> Outcomes()
    {
        var list = new List<Outcome>();
        switch (Form)
        {
            case StepForm.Agent or StepForm.Decision:
                list.AddRange(DeclaredOutcomes);
                break;
            case StepForm.Action:
                if (Descriptor is { } c)
                    list.AddRange(c.Outcomes);
                break;
            default:
                list.AddRange(Actions.JoinOutcomes);
                break;
        }

        if (ConsumesAttempts)
            list.Add(new Outcome(Actions.AttemptsExhausted, OutcomeClass.Failure));
        return list;
    }

    /// <summary>An action step's descriptor in the current registry; null for any other step, or an unknown action.</summary>
    public ActionDescriptor? Descriptor => Form == StepForm.Action ? Actions.Get(Action) : null;

    /// <summary>Agent steps and actions use attempts; decisions and joins do not.</summary>
    public bool ConsumesAttempts => Form is StepForm.Agent or StepForm.Action;

    /// <summary>The step's map as written, after fragment substitution, so a patch can change one field.</summary>
    public YMap? Source { get; set; }

    public override string ToString() => Id;
}

/// <summary>A <c>use</c> of a fragment, kept for the readable form and for declarative tracker updates.</summary>
public sealed record FragmentInstance(string Id, ItemRef Fragment, Scope Scope, bool Protected, TrackerSpec? Tracker, SourceLocation Location,
    string? Name = null, string? Description = null)
{
    public string? FirstStepId { get; set; }
}

/// <summary>A template after fragment and <c>for_each</c> expansion, with routes resolved.</summary>
public sealed partial class Plan
{
    public required DocumentInfo Document { get; init; }
    public required Scope Root { get; init; }

    /// <summary>The top-level sequence. Containers hold their branches' steps.</summary>
    public List<Step> Steps { get; } = [];

    public List<FragmentInstance> Instances { get; } = [];

    /// <summary>Fragment parameters used through <c>{ param: }</c>, as "&lt;scope id&gt;|&lt;name&gt;".</summary>
    public HashSet<string> SubstitutedParameters { get; } = [];

    /// <summary>Expressions outside steps: fragment bindings, parameter defaults, the branch pattern.</summary>
    public List<Expression> OtherExpressions { get; } = [];

    /// <summary>Every step, depth first, in document order: a container before its branches' steps.</summary>
    public IEnumerable<Step> AllSteps => Walk(Steps);

    static IEnumerable<Step> Walk(IEnumerable<Step> steps)
    {
        foreach (var step in steps)
        {
            yield return step;
            if (step.Container is { } container)
                foreach (var branch in container.Branches)
                    foreach (var inner in Walk(branch.Steps))
                        yield return inner;
        }
    }

    public IEnumerable<Expression> AllExpressions => AllSteps.SelectMany(s => s.Expressions).Concat(OtherExpressions);
}
