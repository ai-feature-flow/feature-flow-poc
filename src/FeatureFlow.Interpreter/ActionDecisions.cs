using FeatureFlow.Model;
using FeatureFlow.Model.Plans;

namespace FeatureFlow.Interpreter;

/// <summary>
/// The decision an engine action raises (docs/04 section 4.5; LOG 331): a decision-kind wait on an action step, of type
/// <c>&lt;level&gt;.merge_action</c>, answered <see cref="Approve"/> or <see cref="Reject"/>. Approval lets the engine
/// merge; rejection ends the step <see cref="Declined"/>, as closing the pull request does (LOG 349). When the commit lacks
/// the evidence the step requires, the choices are <see cref="WithoutEvidence"/> instead.
/// <c>scm.merge</c> is the only action that raises an action decision: <c>Waits.ActionDecisionOf</c> and
/// <c>Waits.IsActionDecision</c> take any decision wait on an action step to be this one, so an action that raises a
/// decision of another type must change them.
/// </summary>
public static class ActionDecisions
{
    public const string Approve = "approve";
    public const string Reject = "reject";

    /// <summary>Merges the commit though evidence is missing. The API takes it, with a reason, only from the <c>merge_anyway</c> override's roles.</summary>
    public const string MergeAnyway = Overrides.MergeAnyway;

    /// <summary>Ends the step <see cref="ChecksFailed"/>, as an unattended merge without evidence ends.</summary>
    public const string CheckAgain = "check_again";

    /// <summary>The step's outcome when the decision is rejected.</summary>
    public const string Declined = "declined";

    /// <summary>The step's outcome when the evidence it requires is missing.</summary>
    public const string ChecksFailed = "checks_failed";

    public static readonly IReadOnlyList<string> Choices = [Approve, Reject];

    /// <summary>The choices when the commit lacks evidence the step requires.</summary>
    public static readonly IReadOnlyList<string> WithoutEvidence = [CheckAgain, MergeAnyway, Reject];
}
