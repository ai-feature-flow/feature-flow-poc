namespace FeatureFlow.Api.Contracts;

/// <summary>
/// A step's form, as the readable form names it: a <c>run.child</c> step is an action, and a fragment's steps are in
/// the plan in its place.
/// </summary>
public enum StepForm
{
    Agent,
    Decision,
    Action,
    Chain,
    Parallel,
    ForEach,
}

/// <summary>
/// <c>GET /runs/{id}/plan</c>: the run's current plan revision: its readable form and each step with its status; and
/// the groups its steps sit in (a fragment's use, a branch of a <c>for_each</c> or <c>parallel</c>).
/// </summary>
public sealed record PlanView(
    string RunId,
    int Revision,
    string Template,
    string Readable,
    IReadOnlyList<PlanStepView> Steps,
    IReadOnlyList<PlanGroupView>? Groups = null);

/// <summary>What a group of steps is: a fragment's use, or one branch of a <c>for_each</c> or <c>parallel</c> step.</summary>
public enum GroupKind
{
    Fragment,
    Branch,
}

/// <summary>How a step of a proposed plan (<c>?proposed=</c>) differs from the current one.</summary>
public enum PlanChange
{
    Added,
    Removed,
    Changed,
}

/// <summary>
/// A group of steps: its id (a fragment's use id, or <c>&lt;container&gt;#&lt;index&gt;</c>), the group or step it sits
/// in, its kind, its label (a fragment use's name, where it has one), for a branch its item, and for a fragment's use its
/// description, as written.
/// </summary>
public sealed record PlanGroupView(string Id, string? Parent, GroupKind Kind, string Label, string? Item, string? Description = null);

/// <summary>
/// A step of the plan: its id and container, its form, what it does, its outcomes, whether it is protected, its status
/// from the run, whether a breakpoint is set on it, and the outcome it was skipped with; the group or step it sits in,
/// how often it ran, its attempts used, allowed and granted, the child run it started, when its status last changed, on a
/// proposed plan how it differs, and its <c>with</c> and <c>limits</c> as written in the plan (block YAML; null where the
/// step gives none), which an amend's <c>set</c> replaces whole. <c>NothingToDo</c> is why the step, an engine action that has
/// ended, had nothing to do; null when it did its work. A step a person skipped has <c>SkippedWith</c> instead.
/// <c>Name</c> and <c>Description</c> are as written in the workflow; null where it gives none.
/// </summary>
public sealed record PlanStepView(
    string Id,
    string? Container,
    StepForm Form,
    string What,
    IReadOnlyList<PlanOutcomeView> Outcomes,
    bool Protected,
    string Status,
    bool Breakpoint,
    string? SkippedWith,
    string? Parent = null,
    int Executions = 0,
    int? AttemptsUsed = null,
    long? AttemptsAllowed = null,
    long AttemptsGranted = 0,
    string? ChildRunId = null,
    DateTimeOffset? ChangedAt = null,
    PlanChange? Change = null,
    string? With = null,
    string? Limits = null,
    string? NothingToDo = null,
    string? Name = null,
    string? Description = null);

/// <summary>
/// <c>GET /runs/{id}/actions</c>: which overrides the caller may not use now, by key (<c>breakpoint</c>, <c>skip</c>,
/// <c>grant_attempts</c>, <c>go_to</c>, <c>replan</c>, <c>amend</c>, <c>change_role</c>, <c>instruct</c>), each with the reason
/// it would be refused with: <see cref="Refused"/> at every step (the caller's roles, or a run that has ended or does not
/// answer), and each step's own. A key in neither is available, though the run may ask for what it does to be confirmed.
/// </summary>
public sealed record RunActionsView(IReadOnlyDictionary<string, string> Refused, IReadOnlyList<StepActionsView> Steps);

/// <summary>
/// A step's refused override keys with why (for <c>go_to</c> and <c>replan</c>, the step as the target), and the
/// outcomes a skip of it may choose.
/// </summary>
public sealed record StepActionsView(string StepId, IReadOnlyDictionary<string, string> Refused, IReadOnlyList<string> SkipOutcomes);

/// <summary>An outcome of a step: its name, its class, where it routes, and the artifacts the step produces on it (by name; empty where none).</summary>
public sealed record PlanOutcomeView(string Name, string Class, string? Route, IReadOnlyList<string>? Produces = null);
