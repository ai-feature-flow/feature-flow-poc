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
}
