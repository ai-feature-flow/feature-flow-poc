using FeatureFlow.Model;
using FeatureFlow.Model.Plans;

namespace FeatureFlow.Interpreter;

/// <summary>
/// The decision an engine action raises (docs/04 section 4.5; LOG 331): a decision-kind wait on an action step, of type
/// <c>&lt;level&gt;.merge_action</c>, answered <see cref="Approve"/> or <see cref="Reject"/>. Approval lets the engine
/// merge; rejection ends the step <see cref="Declined"/>, as closing the pull request does (LOG 349). When the commit lacks
/// the evidence the step requires, the choices are <see cref="WithoutEvidence"/> instead.
/// <c>scm.merge</c> is the only action that raises an action decision: <c>RunCore.ActionDecisionOf</c> and
/// <c>RunCore.IsActionDecision</c> take any decision wait on an action step to be this one, so an action that raises a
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

/// <summary>
/// The decision an engine action raises while it runs (docs/04 section 4.5; LOG 331): <c>scm.merge</c>'s
/// <c>&lt;level&gt;.merge_action</c>. It is a decision-kind wait on the action step, not a step of its own, so approval
/// rules on its type apply as on any decision. The step goes on watching the code host while it is open: an approval
/// restarts the same execution so the engine merges, a rejection ends the step <c>declined</c>, and a step that
/// ends first (a merge on the code host, LOG 341) closes it as answered there. An approval that did not merge (the code host
/// refused, or the branch moved) is followed by another decision in the same execution, saying why.
/// </summary>
public sealed partial class RunCore
{
    /// <summary>The open decision a running action raised, if any.</summary>
    OpenWait? ActionDecisionOf(string stepId) =>
        State.Waits.FirstOrDefault(w => w.Kind == WaitKind.Gate && w.StepId == stepId && StepById(stepId)?.Form == StepForm.Action);

    /// <summary>Whether a wait is a decision an action raised: its step goes on running while it is open.</summary>
    bool IsActionDecision(OpenWait wait) => wait.Kind == WaitKind.Gate && StepById(wait.StepId)?.Form == StepForm.Action;

    /// <summary>The type of the decision a step's action raises, at the run's level: its descriptor's <see cref="ActionDescriptor.GateType"/>.</summary>
    public string? ActionDecisionTypeOf(string stepId) => StepById(stepId)?.Descriptor?.GateType(Plan.Document.Level ?? "run");

    /// <summary>The state of the latest decision a step's execution raised: null when none, <c>open</c>, or the answer given.</summary>
    public string? ActionDecisionState(string stepId) =>
        ActionDecisionOf(stepId) is not null ? "open" : State.Steps.GetValueOrDefault(stepId)?.Current?.ActionAnswer;

    /// <summary>Who gave the answer <see cref="ActionDecisionState"/> says, or null while there is none.</summary>
    string? ActionDecisionActor(string stepId) => State.Steps.GetValueOrDefault(stepId)?.Current?.ActionAnswer is null
        ? null
        : State.Closed.LastOrDefault(c => c.Kind == WaitKind.Gate && c.StepId == stepId && c.How == WaitEnds.Answered)?.Actor;

    /// <summary>
    /// Opens the action's decision. The step's activity has ended, so the same execution is started again at once and goes
    /// on watching while the decision is open (<see cref="WaitingOn"/> does not hold it): no attempt is used.
    /// An earlier answer in the execution is spent: the new decision needs its own.
    /// </summary>
    ApplyResult RequestActionDecision(ActionDecisionRequested r)
    {
        if (StepById(r.StepId) is not { Form: StepForm.Action } step || !State.InFlight.Contains(r.StepId))
            return ApplyResult.Refused($"{r.StepId} is not a running action");
        if (ActionDecisionOf(step.Id) is { } open)
            return ApplyResult.Refused($"{step.Id} already has a decision open ({open.Id})");
        Record(step.Id).Current!.ActionAnswer = null;
        var wait = AddWait(new OpenWait(NewWaitId("gate"), WaitKind.Gate, step.Id, null, r.Reason) { Options = r.Choices });
        LeaveInFlight(step.Id);
        State.Pending.Insert(0, new Entry(step.Id, false, Resumes: true));
        Trace("decision_opened", step.Id, $"{wait.Id} ({ActionDecisionTypeOf(step.Id)}): {r.Reason}");
        Progressed();
        return ApplyResult.Ok;
    }

    /// <summary>Why an answer to an action's decision would be refused, or null.</summary>
    static string? ActionAnswerError(DecisionAnswered a, OpenWait wait) =>
        ActionChoices(wait).Contains(a.Outcome)
            ? a.Artifacts is { Count: > 0 } ? $"{a.StepId}: an answer to its decision produces no artifacts" : null
            : $"{a.StepId}: '{a.Outcome}' is not an answer to its decision ({string.Join(", ", ActionChoices(wait))})";

    /// <summary>The choices that answer an action's decision.</summary>
    static IReadOnlyList<string> ActionChoices(OpenWait wait) => wait.Options ?? ActionDecisions.Choices;

    /// <summary>
    /// A person answered the action's decision. Approve or merge anyway: the running watch is stopped and the same execution
    /// started again, now to merge. Reject: the step ends <c>declined</c> and its watch is cancelled (LOG 349); check again
    /// ends it <c>checks_failed</c> the same way.
    /// </summary>
    ApplyResult AnswerActionDecision(Step step, OpenWait wait, DecisionAnswered a)
    {
        if (ActionAnswerError(a, wait) is { } error)
            return ApplyResult.Refused(error);
        RemoveWait(wait, WaitEnds.Answered);
        var record = Record(step.Id);
        var running = LeaveInFlight(step.Id);
        State.Pending.RemoveAll(e => e.StepId == step.Id && e.Resumes);
        if (running)
            outbox.Add(new CancelStep(step.Id));
        if (a.Outcome is ActionDecisions.Approve or ActionDecisions.MergeAnyway)
        {
            record.Current!.ActionAnswer = a.Outcome;
            State.Pending.Insert(0, new Entry(step.Id, false, Resumes: true));
            return ApplyResult.Ok;
        }

        if (CountsRaces(step))
            record.AttemptsUsed++;
        Finish(step, record, a.Outcome == ActionDecisions.CheckAgain ? ActionDecisions.ChecksFailed : ActionDecisions.Declined);
        return ApplyResult.Ok;
    }

    /// <summary>
    /// An action ended while its decision was open: the decision closes. Ended with an outcome (a person merged or closed
    /// the pull request on the code host) it is answered there, not through Feature Flow, and nothing else is raised (LOG 341).
    /// </summary>
    void CloseActionDecision(string stepId, string? outcome)
    {
        if (ActionDecisionOf(stepId) is not { } wait)
            return;
        if (outcome is not null)
            Trace("answered", wait.Id, $"on the code host, not through Feature Flow: {stepId} ended {outcome} before {ActionDecisionTypeOf(stepId)} was answered");
        CloseWaitFor(wait, outcome is null ? WaitEnds.StepEnded : WaitEnds.AnsweredOnCodeHost);
    }
}
