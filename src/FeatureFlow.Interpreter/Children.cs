using FeatureFlow.Model;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Interpreter;

/// <summary>
/// What a child run starts with (docs/03 section 9.2): its workflow id (its run id), template, parameters as JSON text, the
/// repositories it is given, its tracker issue, this run's artifacts as they are now, as its parent's and its root's, and this
/// run's rendered run context, which the child's agents read first (docs/04 section 3.5; LOG 19).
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
/// Child runs (docs/03 section 9; docs/02 section 3): the core decides when a <c>run.child</c> step starts its child
/// (<see cref="StartChild"/>) and when one is no longer needed (<see cref="CancelChild"/>), and holds the children that run
/// (<see cref="RunState.Children"/>), so they are carried with the rest of its state over a hand-over.
/// </summary>
public sealed partial class RunCore
{
    /// <summary>The <c>run.child</c> step that started a running child, or null when no running child has that workflow id.</summary>
    public string? ChildStep(string workflowId) => State.Children.LastOrDefault(c => c.WorkflowId == workflowId)?.StepId;

    /// <summary>Every child run this run started, running or ended: one per execution of each <c>run.child</c> step (LOG 215).</summary>
    public IReadOnlyList<string> ChildrenStarted() =>
        State.Steps.Where(kv => StepById(kv.Key)?.Descriptor?.Handling == ActionHandling.ChildRun).OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .SelectMany(kv => Enumerable.Range(1, kv.Value.Executions).Select(n => $"{Run.Id}.{kv.Key}.{n}")).ToList();

    ApplyResult StartedChild(ChildStarted c)
    {
        State.Children.Add(new ChildRun(c.StepId, c.Execution, c.WorkflowId));
        Trace("child_started", c.StepId, c.WorkflowId);
        return ApplyResult.Ok;
    }

    /// <summary>
    /// A child has ended: it is no longer running, and its step completes with the outcome of the child's status if it still
    /// runs the execution that started the child. An end the step's contract refuses stops the step for a person.
    /// </summary>
    ApplyResult EndedChild(ChildEnded e)
    {
        var at = State.Children.FindLastIndex(c => c.WorkflowId == e.WorkflowId);
        if (at < 0)
            return ApplyResult.Refused($"{e.WorkflowId} is not a running child of this run");
        var child = State.Children[at];
        State.Children.RemoveAt(at);
        if (!IsCurrent(child.StepId, child.Execution))
            return ApplyResult.Ok;
        if (Apply(new StepCompleted(child.StepId, ChildOutcome(e.Status), Artifacts: e.Artifacts)) is { Accepted: false } refused)
            Apply(new StepCannotAnswer(child.StepId, "the child's end could not be applied: " + string.Join("; ", refused.Errors)));
        return ApplyResult.Ok;
    }
}
