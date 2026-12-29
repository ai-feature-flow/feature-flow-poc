using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Interpreter;

/// <summary>Where a person's answer (<see cref="RunCore.Route"/>) or override (<see cref="RunCore.RouteOverride"/>) goes.</summary>
public abstract record AnswerRoute;

/// <summary>
/// The same answer as the one the wait was answered with, or the same override as the one applied with its id: succeeds
/// without a second effect (LOG 58). An override's keeps the result it was first applied with.
/// </summary>
public sealed record Duplicate(string? Result = null) : AnswerRoute;

/// <summary>Refused: a conflicting answer, a question that timed out, an answer of the wrong kind, or one the run would not apply.</summary>
/// <remarks><see cref="Confirm"/> is set where the person may go on by confirming what the action would do now.</remarks>
public sealed record Refused(string Error, Impact? Confirm = null) : AnswerRoute
{
    [return: NotNullIfNotNull(nameof(error))]
    public static implicit operator Refused?(string? error) => error is null ? null : new Refused(error);
}

/// <summary>Accepted: the core input the answer stands for, which <see cref="RunCore.Answer"/> applies.</summary>
public sealed record Applies(RunInput Input) : AnswerRoute;

/// <summary>A session's submission (docs/04 section 4.4): the shell imports the session's files first, then gives them to <see cref="RunCore.Answer"/>.</summary>
public sealed record Submits(string StepId) : AnswerRoute;

/// <summary>
/// A library override (docs/08 section 5.2): the shell stores <see cref="Content"/> for <see cref="Item"/> (an activity), the
/// core applies it as <see cref="LibraryOverridden"/>, and <see cref="RunCore.Override"/> records it with the stored result.
/// </summary>
public sealed record StoresLibrary(string Item, string Content) : AnswerRoute;

/// <summary>What <see cref="RunCore.Override"/> did: refused with <see cref="Error"/>, or applied (or a duplicate) with the reply's <see cref="Result"/>, and whether an abort asked for the run's open pull requests to be closed.</summary>
public sealed record OverrideOutcome(string? Error, string Result = "", bool ClosePullRequests = false);

/// <summary>
/// One routing for every human wait (docs/04 section 4): gates, agents' questions, interventions, patch approvals and
/// breakpoints open here, are answered through <see cref="Route"/> and <see cref="Answer"/>, and close here, each close kept
/// in <see cref="RunState.Closed"/> and each change in <see cref="RunState.WaitChanges"/> for the shell's records. The update
/// validator calls <see cref="Route"/> alone; the handler calls <see cref="Answer"/>, which routes the same way, so the two
/// cannot disagree.
/// </summary>
public sealed partial class RunCore
{
    // ---- Opening and closing ----------------------------------------------------------------------

    OpenWait AddWait(OpenWait wait)
    {
        run.State.Waits.Add(wait);
        run.State.WaitChanges.Add(new WaitChange(wait, true));
        // Every kind of wait is reminded, questions included (LOG 403).
        if (run.Options.ReminderInterval is { } interval)
            run.Outbox.Add(new ArmReminder(wait.Id, 1, interval));
        return wait;
    }

    void RemoveWait(OpenWait wait, string how)
    {
        run.State.Waits.Remove(wait);
        run.State.Closed.Add(new ClosedWait(wait.Id, wait.Kind, wait.StepId, how));
        run.State.WaitChanges.Add(new WaitChange(wait, false));
    }

    /// <summary>Closes a wait no one answered, on the timeline and for the shell.</summary>
    void CloseWaitFor(OpenWait wait, string how)
    {
        RemoveWait(wait, how);
        run.Trace("wait_closed", wait.StepId, wait.Id);
        run.Outbox.Add(new CloseWait(wait.Id, wait.StepId));
    }

    /// <summary>
    /// The timers and reminders the open waits need, for a shell starting again after a hand-over: each deadline, and each
    /// wait's next reminder a whole interval from now, so it may come up to one interval late (LOG 402).
    /// </summary>
    public IReadOnlyList<Command> Timers() =>
    [
        .. run.State.Waits.Where(w => w.Deadline is not null).Select(w => new ArmTimer(w.Id, w.Deadline!.Value)),
        .. run.Options.ReminderInterval is { } interval ? run.State.Waits.Select(w => new ArmReminder(w.Id, w.Reminders + 1, interval)) : [],
    ];

    /// <summary>
    /// A wait's reminder is due (docs/04 section 4): only the next reminder of a wait still open counts, so a repeated or late
    /// one, or a closed wait's, does nothing. It is traced <c>reminded</c> on the wait for the notifier, and the next is armed.
    /// </summary>
    ApplyResult Remind(ReminderDue r)
    {
        var at = run.State.Waits.FindIndex(w => w.Id == r.WaitId);
        if (at < 0 || run.State.Waits[at].Reminders != r.Number - 1 || run.Options.ReminderInterval is not { } interval)
            return ApplyResult.Ok;
        run.State.Waits[at] = run.State.Waits[at] with { Reminders = r.Number };
        run.Trace(new TraceEntry("reminded", r.WaitId, r.Number.ToString(CultureInfo.InvariantCulture)) { Reminder = r.Number });
        run.Outbox.Add(new ArmReminder(r.WaitId, r.Number + 1, interval));
        return ApplyResult.Ok;
    }

    // ---- Questions (docs/04 section 3.4; LOG 93 as amended by LOG 364) --------------------------------

    ApplyResult OpenQuestion(QuestionOpened q)
    {
        if (run.State.Waits.Any(w => w.Id == q.QuestionId) || run.State.Closed.Any(c => c.Id == q.QuestionId))
            return ApplyResult.Ok;
        if (run.StepById(q.StepId) is null || !run.State.InFlight.Contains(q.StepId) || q.StepKey != run.StepKey(q.StepId, run.Record(q.StepId).Executions))
            return ApplyResult.Refused($"{q.StepId} is not running as {q.StepKey}: question {q.QuestionId} is not held");
        var deadline = q.At + q.Timeout;
        AddWait(new OpenWait(q.QuestionId, WaitKind.Question, q.StepId, null, q.Text)
        {
            StepKey = q.StepKey,
            Options = q.Options.ToList(),
            Deadline = deadline,
        });
        run.Outbox.Add(new ArmTimer(q.QuestionId, deadline));
        return ApplyResult.Ok;
    }

    ApplyResult AnswerQuestion(QuestionAnswered q)
    {
        if (run.State.Waits.FirstOrDefault(w => w.Id == q.WaitId && w.Kind == WaitKind.Question) is not { } wait)
            return ApplyResult.Refused($"no question is open as {q.WaitId}");
        RemoveWait(wait, WaitEnds.Answered);
        return ApplyResult.Ok;
    }

    /// <summary>On timeout the agent is told no answer came, and carries on (docs/04 section 3.4; LOG 18). A timer for a closed wait does nothing.</summary>
    ApplyResult TimerFired(WaitTimerFired t)
    {
        if (run.State.Waits.FirstOrDefault(w => w.Id == t.WaitId) is { Kind: WaitKind.Question, Deadline: { } deadline } question && t.At >= deadline)
        {
            RemoveWait(question, WaitEnds.TimedOut);
            run.Trace("question_timed_out", question.StepId, question.Id);
        }

        return ApplyResult.Ok;
    }

    // ---- Records ----------------------------------------------------------------------------------

    string NewWaitId(string kind) => $"{kind}-{run.State.NextWaitNumber++}";

    ApplyResult OpenSession(GateSessionOpened s)
    {
        var at = run.State.Waits.FindIndex(w => w.Id == s.WaitId && w.Kind == WaitKind.Gate);
        if (at < 0)
            return ApplyResult.Refused($"no gate is open as {s.WaitId}");
        run.State.Waits[at] = run.State.Waits[at] with { Session = true };
        return ApplyResult.Ok;
    }

    /// <summary>The open decision a running action raised, if any.</summary>
    OpenWait? ActionDecisionOf(string stepId) =>
        run.State.Waits.FirstOrDefault(w => w.Kind == WaitKind.Gate && w.StepId == stepId && run.StepById(stepId)?.Form == StepForm.Action);

    /// <summary>Whether a wait is a decision an action raised: its step goes on running while it is open.</summary>
    bool IsActionDecision(OpenWait wait) => wait.Kind == WaitKind.Gate && run.StepById(wait.StepId)?.Form == StepForm.Action;

    /// <summary>The type of the decision a step's action raises, at the run's level: its descriptor's <see cref="ActionDescriptor.GateType"/>.</summary>
    public string? ActionDecisionTypeOf(string stepId) => run.StepById(stepId)?.Descriptor?.GateType(run.Plan.Document.Level ?? "run");

    /// <summary>The state of the latest decision a step's execution raised: null when none, <c>open</c>, or the answer given.</summary>
    public string? ActionDecisionState(string stepId) =>
        ActionDecisionOf(stepId) is not null ? "open" : run.State.Steps.GetValueOrDefault(stepId)?.Current?.ActionAnswer;

    /// <summary>Who gave the answer <see cref="ActionDecisionState"/> says, or null while there is none.</summary>
    string? ActionDecisionActor(string stepId) => run.State.Steps.GetValueOrDefault(stepId)?.Current?.ActionAnswer is null
        ? null
        : run.State.Closed.LastOrDefault(c => c.Kind == WaitKind.Gate && c.StepId == stepId && c.How == WaitEnds.Answered)?.Actor;

    /// <summary>The choices that answer an action's decision.</summary>
    static IReadOnlyList<string> ActionChoices(OpenWait wait) => wait.Options ?? ActionDecisions.Choices;
}
