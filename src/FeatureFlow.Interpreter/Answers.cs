using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model.Plans;

namespace FeatureFlow.Interpreter;

/// <summary>Where a person's answer (<see cref="RunCore.Route"/>) or override (<see cref="RunCore.RouteOverride"/>) goes.</summary>
public abstract record AnswerRoute;

/// <summary>
/// The same answer as the one the wait was answered with, or the same override as the one applied with its id: succeeds
/// without a second effect. An override's keeps the result it was first applied with.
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

/// <summary>A session's submission: the shell imports the session's files first, then gives them to <see cref="RunCore.Answer"/>.</summary>
public sealed record Submits(string StepId) : AnswerRoute;

/// <summary>
/// A library override: the shell stores <see cref="Content"/> for <see cref="Item"/> (an activity), the
/// core applies it as <see cref="LibraryOverridden"/>, and <see cref="RunCore.Override"/> records it with the stored result.
/// </summary>
public sealed record StoresLibrary(string Item, string Content) : AnswerRoute;

/// <summary>
/// What <see cref="RunCore.Override"/> did: refused with <see cref="Error"/>, or applied (or a duplicate) with the reply's
/// <see cref="Result"/>, and whether an abort asked for the run's open pull requests to be closed.
/// </summary>
public sealed record OverrideOutcome(string? Error, string Result = "", bool ClosePullRequests = false);

/// <summary>
/// One routing for every human wait's answer: whether an answer is a duplicate, refused, a submission or an input to
/// apply. It changes nothing, so the update's validator and its handler cannot disagree.
/// </summary>
internal sealed class Answers(RunData run, Waits waits, ProtectedSteps protectedSteps, RunOverrides overrides)
{
    /// <summary>The answers to a patch approval.</summary>
    public static readonly IReadOnlyList<string> PatchChoices = ["approve", "reject"];

    /// <summary>
    /// Where an answer goes, without changing anything: a duplicate, refused with the reason, the input to apply, or a session
    /// submission to import first. <paramref name="submitting"/>: the shell is importing a submission to this wait now.
    /// </summary>
    public AnswerRoute Route(AnswerArgs a, bool submitting = false)
    {
        if (run.State.Closed.LastOrDefault(c => c.Id == a.WaitId) is { } closed)
        {
            if (closed.How == WaitEnds.Answered)
                return closed.Key == Key(a) ? new Duplicate() : new Refused($"conflict: {a.WaitId} was already answered ({closed.Key})");
            if (closed.Kind == WaitKind.Question)
                return new Refused(closed.How == WaitEnds.TimedOut
                    ? $"timed out: the agent has carried on without an answer to {a.WaitId}"
                    : $"step ended: {closed.StepId} stopped running before {a.WaitId} was answered, so no agent is left to read it");
        }

        if (run.State.Status != RunStatus.Running)
            return new Refused($"the run has ended ({run.State.Status.Name()})");
        if (run.State.Waits.FirstOrDefault(w => w.Id == a.WaitId) is not { } wait)
            return new Refused($"no wait is open as {a.WaitId}");

        RunInput input;
        switch (wait.Kind)
        {
            case WaitKind.Question:
                if (string.IsNullOrWhiteSpace(a.Outcome))
                    return new Refused($"{a.WaitId} is a question: answer with text");
                return new Applies(new QuestionAnswered(a.WaitId, a.Outcome));
            case WaitKind.Gate:
                var step = run.StepById(wait.StepId);
                if (wait.Session && step is not null)
                {
                    if (SessionAnswerError(a, step, submitting) is { } refused)
                        return new Refused(refused);
                    if (a.Revision is not null)
                        return new Submits(step.Id);
                }
                else if (a.Revision is not null)
                    return new Refused($"{a.WaitId} is not an open session of run {run.Info.Id}: nothing to submit");

                if (a.Outcome is null)
                    return new Refused($"{a.WaitId} is a gate: answer with an outcome");
                if (step is { Decision.Session: null } && ArtifactsMissing(a, step) is { } missing)
                    return new Refused(missing);
                // An answer's artifacts (a person's triage) become the decision step's, as a completed step's do.
                input = new DecisionAnswered(wait.StepId, a.Outcome, a.Artifacts, a.Actor);
                break;
            case WaitKind.PatchApproval:
                if (a.Action is not ("approve" or "reject"))
                    return new Refused($"{a.WaitId} is a patch approval: answer {Or(PatchChoices)}");
                input = new PatchAnswered(a.WaitId, a.Action == "approve", a.Actor);
                break;
            default:
                // A breakpoint's continue may come as its outcome (ff run answer <run> <wait> continue).
                var choices = Recoveries.For(wait.Kind);
                var name = wait.Kind == WaitKind.Breakpoint ? a.Action ?? a.Outcome : a.Action;
                if (!choices.Contains(name) || Recoveries.Parse(name) is not { } kind)
                    return new Refused($"{a.WaitId} is a{(wait.Kind == WaitKind.Breakpoint ? " breakpoint" : "n intervention")}: answer {Or(choices)}");
                input = new InterventionAnswered(a.WaitId,
                    new Recovery(kind, a.StepId, a.CleanUp, a.Attempts, a.Status is null ? null : RunStatuses.Parse(a.Status), a.BeyondHardCeiling,
                        a.Reason, a.Skips));
                break;
        }

        return InputError(input) is { } refusal ? refusal : new Applies(input);
    }

    /// <summary>What an answer is compared by: a decision's outcome or a question's text, else the action with its arguments.</summary>
    public static string Key(AnswerArgs a) =>
        a.Outcome ?? string.Join(" ", new[] { a.Action, a.StepId, a.CleanUp ? "clean_up" : null,
                a.Attempts > 0 ? a.Attempts.ToString(CultureInfo.InvariantCulture) : null, a.Status,
                a.Skips is { Count: > 0 } ? "skips " + string.Join(", ", a.Skips) : null }
            .Where(x => x is not null));

    /// <summary>Why the core would refuse an answer's input now, or null.</summary>
    Refused? InputError(RunInput input) => input switch
    {
        DecisionAnswered d => GateAnswerError(d, out _),
        InterventionAnswered i => RecoveryError(i, out _),
        _ => null,
    };

    /// <summary>Why an answer to the gate at a step would be refused, or null.</summary>
    public string? GateAnswerError(DecisionAnswered a, out OpenWait? wait)
    {
        wait = run.State.Waits.FirstOrDefault(w => w.Kind == WaitKind.Gate && w.StepId == a.StepId);
        if (wait is null || run.StepById(a.StepId) is not { } step)
            return $"no decision is open at {a.StepId}";
        if (waits.IsActionDecision(wait))
            return ActionAnswerError(a, wait);
        return step.DeclaredOutcomes.Any(o => o.Name == a.Outcome)
            ? StepContracts.SessionArtifactsError(step, a)
            : $"{a.StepId}: '{a.Outcome}' is not a declared outcome ({string.Join(", ", step.DeclaredOutcomes.Select(o => o.Name))})";
    }

    /// <summary>
    /// An answer to a gate with no session gives the artifacts its outcome promises (a person's triage); a session's
    /// gate is submitted from its commit instead.
    /// </summary>
    static string? ArtifactsMissing(AnswerArgs a, Step step)
    {
        var missing = StepContracts.Promised(step, a.Outcome!).Where(n => a.Artifacts?.ContainsKey(n) != true).ToList();
        return missing.Count == 0 ? null : $"{a.WaitId}: '{a.Outcome}' must give artifact {string.Join(", ", missing)}";
    }

    /// <summary>Why an answer to an action's decision would be refused, or null.</summary>
    public static string? ActionAnswerError(DecisionAnswered a, OpenWait wait) =>
        Waits.ActionChoices(wait).Contains(a.Outcome)
            ? a.Artifacts is { Count: > 0 } ? $"{a.StepId}: an answer to its decision produces no artifacts" : null
            : $"{a.StepId}: '{a.Outcome}' is not an answer to its decision ({string.Join(", ", Waits.ActionChoices(wait))})";

    /// <summary>
    /// Why an answer to a session's gate is refused, or null. Only a submission (an answer with the exact commit) takes the
    /// outcome that promises the session's files, and its artifacts come from the run's own import, never the request.
    /// </summary>
    string? SessionAnswerError(AnswerArgs answer, Step step, bool submitting)
    {
        var session = SessionNames.Id(run.Info.Id, answer.WaitId);
        if (submitting)
            return $"session {session} is being submitted";
        if (answer.Revision is null)
            return answer.Outcome is { } outcome && StepContracts.Promised(step, outcome).Count > 0
                ? $"{answer.WaitId} is session {session}: '{outcome}' takes the session's files, so submit it (ff session submit {session})"
                : null;
        if (answer.Artifacts is not null)
            return $"session {session}: a submission's artifacts are imported by the run from the commit, not given";
        return answer.Outcome == StepContracts.SubmitOutcome(step)
            ? null
            : $"session {session}: a submission takes '{StepContracts.SubmitOutcome(step)}', not '{answer.Outcome}'";
    }

    /// <summary>Statuses a person may end a run with. <c>completed</c> is not one: only an end route completes a run.</summary>
    public static readonly IReadOnlyList<RunStatus> EndableStatuses = [RunStatus.Failed, RunStatus.Rejected, RunStatus.Partial, RunStatus.Aborted];

    public Refused? RecoveryError(InterventionAnswered i, out OpenWait? wait)
    {
        wait = run.State.Waits.FirstOrDefault(w => w.Id == i.WaitId && w.Kind is WaitKind.Intervention or WaitKind.Breakpoint);
        if (wait is null)
            return $"no intervention or breakpoint is open as {i.WaitId}";
        var action = i.Action;
        switch (action.Kind)
        {
            case RecoveryKind.Continue when wait.Kind != WaitKind.Breakpoint:
                return $"{i.WaitId} is an intervention; continue answers a breakpoint";
            case RecoveryKind.Retry or RecoveryKind.Continue:
                return run.StepById(wait.StepId) is null ? $"{wait.StepId} is not a step of plan revision {run.State.Revision}; go to another step" : null;
            case RecoveryKind.GrantAttempts:
                if (run.StepById(wait.StepId) is null)
                    return $"{wait.StepId} is not a step of plan revision {run.State.Revision}";
                // A grant at a step that uses no attempts (a decision, a join) raises the run ceiling alone.
                return overrides.GrantError(run.StepById(wait.StepId)!.ConsumesAttempts ? wait.StepId : null,
                    action.Attempts, action.BeyondHardCeiling, action.Reason);
            case RecoveryKind.GoTo:
                if (action.StepId is null || run.FindIn(action.StepId) is not { } target)
                    return $"go to: '{action.StepId}' is not a step of plan revision {run.State.Revision}";
                return action.CleanUp && run.StepById(target)?.Form == StepForm.Decision
                    ? $"go to: {target} is a decision, which touches no repository; clean_up resets to where a step started, so go to the step after it"
                    : RunOverrides.Unconfirmed($"go to {target}", new([.. protectedSteps.Bypassed([wait.StepId], target)], []),
                        new(action.Skips ?? [], []), action.Reason);
            case RecoveryKind.Replan:
                if (action.StepId is null || run.FindIn(action.StepId) is not { } id)
                    return $"re-plan: '{action.StepId}' is not a step of plan revision {run.State.Revision}";
                return run.StepById(id)?.Agent?.Planning is null
                    ? $"re-plan: {id} is not an agent step with planning authority"
                    : RunOverrides.Unconfirmed($"re-plan from {id}", new([.. protectedSteps.Bypassed([wait.StepId], id)], []),
                        new(action.Skips ?? [], []), action.Reason);
            case RecoveryKind.End:
                return action.Status is { } status && EndableStatuses.Contains(status)
                    ? null
                    : $"end: the status must be one of {string.Join(", ", EndableStatuses.Select(s => s.Name()))}";
            default:
                return $"unknown recovery action {action.Kind}";
        }
    }

    static string Or(IReadOnlyList<string> choices) =>
        choices.Count < 2 ? string.Join("", choices) : $"{string.Join(", ", choices.Take(choices.Count - 1))} or {choices[^1]}";
}
