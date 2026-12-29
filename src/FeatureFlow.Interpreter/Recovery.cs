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

    /// <summary>A <c>run.child</c> step's outcome from the child's run status (docs/03 section 9.3).</summary>
    public static string ChildOutcome(RunStatus status) => status switch
    {
        RunStatus.Completed => "completed",
        RunStatus.Partial => "partial",
        RunStatus.Rejected => "rejected",
        _ => "failed",
    };
}
