using FeatureFlow.Model;
using FeatureFlow.Model.Plans;

namespace FeatureFlow.Interpreter;

/// <summary>
/// Where the run is (docs/01 section 1.2): the steps entered and not started, the steps running, the open waits and the parallels and
/// chains that have started; and stopping any of it, up to the whole run. It enters nothing but the target of a move.
/// </summary>
public sealed partial class RunCore
{
    /// <summary>Where the run is: steps entered and not started, steps running, steps waiting for a person, and parallels that have started.</summary>
    List<string> Positions() =>
        State.Pending.Select(e => e.StepId).Concat(State.InFlight)
            .Concat(State.Waits.Where(w => w.Kind != WaitKind.PatchApproval).Select(w => w.StepId))
            .Concat(State.Containers.Where(c => c.Value.Active).Select(c => c.Key)).Distinct().ToList();

    /// <summary>The steps running now, and those interrupted and waiting to resume.</summary>
    IEnumerable<string> Running() => State.InFlight.Concat(State.Pending.Where(e => e.Resumes).Select(e => e.StepId)).Distinct();

    /// <summary>What a move would cancel, as <see cref="MoveTo"/> does: the running steps, active parallels and chains, and the steps (else the wait itself) with an open wait.</summary>
    List<string> Stopping() =>
        Running().Concat(State.Containers.Where(c => c.Value.Active).Select(c => c.Key))
            .Concat(State.Waits.Select(w => w.StepId.Length > 0 ? w.StepId : w.Id)).Distinct().ToList();

    /// <summary>Whether a step's result still belongs to the run: the run goes on and the step runs the execution that started it.</summary>
    public bool IsCurrent(string stepId, int execution) =>
        State.Status == RunStatus.Running && State.InFlight.Contains(stepId) && State.Steps.GetValueOrDefault(stepId)?.Executions == execution;

    /// <summary>Whether a step, or one inside it, is running, waiting for a person or about to start.</summary>
    public bool IsBusy(string stepId) => Busy(stepId, null) is not null;

    /// <summary>A step at or inside the target that is running or waiting for a person, or an entered container.</summary>
    string? Busy(string target, string? except)
    {
        bool At(string id) => id != except && (id == target || InContainer(id, target));
        return State.InFlight.FirstOrDefault(At)
               ?? State.Waits.Select(w => w.StepId).FirstOrDefault(At)
               ?? State.Pending.Select(e => e.StepId).FirstOrDefault(At)
               ?? (State.Containers.TryGetValue(target, out var c) && c.Active ? target : null);
    }

    string? BusyError(string op, string target, string? except) =>
        Busy(target, except) is { } busy ? $"{op}: {busy} is running or waiting{(busy == target ? "" : $" inside {target}")}" : null;

    /// <summary>
    /// A step stops running, however it ended (completed, failed, cannot answer, interrupted, cancelled, or waiting at its
    /// action's gate): its questions close, since no agent is left to read the answer (LOG 361). Returns whether it was running.
    /// </summary>
    bool LeaveInFlight(string stepId)
    {
        foreach (var question in State.Waits.Where(w => w.Kind == WaitKind.Question && w.StepId == stepId).ToList())
            RemoveWait(question, WaitEnds.StepEnded);
        return State.InFlight.Remove(stepId);
    }

    /// <summary>Cancels a running step, or one interrupted and waiting to resume, and notes it on the timeline.</summary>
    void Stop(string stepId)
    {
        LeaveInFlight(stepId);
        State.Pending.RemoveAll(e => e.StepId == stepId && e.Resumes);
        Trace("cancelled", stepId);
        Cancel(stepId);
    }

    /// <summary>Stops a running step: its activity, and the child run a <c>run.child</c> step started.</summary>
    void Cancel(string stepId)
    {
        outbox.Add(new CancelStep(stepId));
        if (State.Children.FindLastIndex(c => c.StepId == stepId) is var at and >= 0)
        {
            outbox.Add(new CancelChild(stepId, State.Children[at].WorkflowId));
            State.Children.RemoveAt(at);
        }
    }

    /// <summary>
    /// Cancels what is still running or queued in a container's branches, once its join has decided. A child's change to this
    /// plan stays with the person asked: it is about the plan, not the branch.
    /// </summary>
    void CancelWithin(string containerId)
    {
        foreach (var id in State.InFlight.Where(id => InContainer(id, containerId)).ToList())
            Stop(id);

        State.Pending.RemoveAll(e => InContainer(e.StepId, containerId));
        foreach (var wait in State.Waits.Where(w => !w.FromChild && InContainer(w.StepId, containerId)).ToList())
            CloseWaitFor(wait, WaitEnds.Withdrawn);
    }

    /// <summary>
    /// Stops what the run is doing and enters <paramref name="target"/>, as <see cref="End"/> stops it without ending: every
    /// step in flight and its child run are cancelled, every open wait withdrawn, every active parallel or chain's branches
    /// cancelled without deciding its join, and nothing else entered. Returns the steps and waits it stopped, in that order.
    /// </summary>
    List<string> MoveTo(string target, bool cleanUp)
    {
        var stopped = new List<string>();
        foreach (var id in Running().ToList())
        {
            Stop(id);
            stopped.Add(id);
        }

        foreach (var (id, container) in State.Containers.Where(c => c.Value.Active))
        {
            container.Active = false;
            for (var i = 0; i < container.Branches.Count; i++)
                if (container.Branches[i] is BranchStatus.Waiting or BranchStatus.Running)
                    container.Branches[i] = BranchStatus.Cancelled;
            Trace("cancelled", id, "its branches stop; the join does not decide");
        }

        State.Pending.Clear();
        foreach (var wait in State.Waits.ToList())
        {
            CloseWaitFor(wait, WaitEnds.Withdrawn);
            stopped.Add(wait.Id);
        }

        State.Pending.Add(new Entry(target, cleanUp));
        return stopped;
    }

    void End(RunStatus status, string stepId, string detail)
    {
        State.Status = status;
        State.StoppedAt.AddRange(Positions().Concat(State.Waits.Select(w => w.StepId)).Append(stepId).Where(id => id.Length > 0).Distinct());
        foreach (var id in State.InFlight.ToList())
        {
            Trace("cancelled", id);
            Cancel(id);
            LeaveInFlight(id);
        }

        State.Pending.Clear();
        foreach (var wait in State.Waits.ToList())
            CloseWaitFor(wait, WaitEnds.Withdrawn);
        Trace("ended", stepId, $"{status.Name()} ({detail})");
        outbox.Add(new EndRun(status));
    }
}
