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
