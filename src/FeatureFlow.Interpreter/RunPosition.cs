using FeatureFlow.Model;
using FeatureFlow.Model.Plans;

namespace FeatureFlow.Interpreter;

/// <summary>
/// Where the run is (docs/01 section 1.2): the steps entered and not started, the steps running, the open waits and the parallels and
/// chains that have started; and stopping any of it, up to the whole run. It enters nothing but the target of a move.
/// </summary>
internal sealed class RunPosition(RunData run, Waits waits)
{
    /// <summary>Where the run is: steps entered and not started, steps running, steps waiting for a person, and parallels that have started.</summary>
    public List<string> Positions() =>
        run.State.Pending.Select(e => e.StepId).Concat(run.State.InFlight)
            .Concat(run.State.Waits.Where(w => w.Kind != WaitKind.PatchApproval).Select(w => w.StepId))
            .Concat(run.State.Containers.Where(c => c.Value.Active).Select(c => c.Key)).Distinct().ToList();

    /// <summary>The steps running now, and those interrupted and waiting to resume.</summary>
    public IEnumerable<string> Running() => run.State.InFlight.Concat(run.State.Pending.Where(e => e.Resumes).Select(e => e.StepId)).Distinct();

    /// <summary>What a move would cancel, as <see cref="MoveTo"/> does: the running steps, active parallels and chains, and the steps (else the wait itself) with an open wait.</summary>
    public List<string> Stopping() =>
        Running().Concat(run.State.Containers.Where(c => c.Value.Active).Select(c => c.Key))
            .Concat(run.State.Waits.Select(w => w.StepId.Length > 0 ? w.StepId : w.Id)).Distinct().ToList();

    /// <summary>Whether a step's result still belongs to the run: the run goes on and the step runs the execution that started it.</summary>
    public bool IsCurrent(string stepId, int execution) =>
        run.State.Status == RunStatus.Running && run.State.InFlight.Contains(stepId) && run.State.Steps.GetValueOrDefault(stepId)?.Executions == execution;

    /// <summary>Whether a step, or one inside it, is running, waiting for a person or about to start.</summary>
    public bool IsBusy(string stepId) => Busy(stepId, null) is not null;

    /// <summary>A step at or inside the target that is running or waiting for a person, or an entered container.</summary>
    string? Busy(string target, string? except)
    {
        bool At(string id) => id != except && (id == target || run.InContainer(id, target));
        return run.State.InFlight.FirstOrDefault(At)
               ?? run.State.Waits.Select(w => w.StepId).FirstOrDefault(At)
               ?? run.State.Pending.Select(e => e.StepId).FirstOrDefault(At)
               ?? (run.State.Containers.TryGetValue(target, out var c) && c.Active ? target : null);
    }

    public string? BusyError(string op, string target, string? except) =>
        Busy(target, except) is { } busy ? $"{op}: {busy} is running or waiting{(busy == target ? "" : $" inside {target}")}" : null;

    /// <summary>
    /// A step stops running, however it ended (completed, failed, cannot answer, interrupted, cancelled, or waiting at its
    /// action's gate): its questions close, since no agent is left to read the answer (LOG 361). Returns whether it was running.
    /// </summary>
    public bool LeaveInFlight(string stepId)
    {
        foreach (var question in run.State.Waits.Where(w => w.Kind == WaitKind.Question && w.StepId == stepId).ToList())
            waits.RemoveWait(question, WaitEnds.StepEnded);
        return run.State.InFlight.Remove(stepId);
    }

    /// <summary>Cancels a running step, or one interrupted and waiting to resume, and notes it on the timeline.</summary>
    public void Stop(string stepId)
    {
        LeaveInFlight(stepId);
        run.State.Pending.RemoveAll(e => e.StepId == stepId && e.Resumes);
        run.Trace("cancelled", stepId);
        Cancel(stepId);
    }

    /// <summary>Stops a running step: its activity, and the child run a <c>run.child</c> step started.</summary>
    void Cancel(string stepId)
    {
        run.Outbox.Add(new CancelStep(stepId));
        if (run.State.Children.FindLastIndex(c => c.StepId == stepId) is var at and >= 0)
        {
            run.Outbox.Add(new CancelChild(stepId, run.State.Children[at].WorkflowId));
            run.State.Children.RemoveAt(at);
        }
    }

    /// <summary>
    /// Cancels what is still running or queued in a container's branches, once its join has decided. A child's change to this
    /// plan stays with the person asked: it is about the plan, not the branch.
    /// </summary>
    public void CancelWithin(string containerId)
    {
        foreach (var id in run.State.InFlight.Where(id => run.InContainer(id, containerId)).ToList())
            Stop(id);

        run.State.Pending.RemoveAll(e => run.InContainer(e.StepId, containerId));
        foreach (var wait in run.State.Waits.Where(w => !w.FromChild && run.InContainer(w.StepId, containerId)).ToList())
            waits.CloseWaitFor(wait, WaitEnds.Withdrawn);
    }

    /// <summary>
    /// Stops what the run is doing and enters <paramref name="target"/>, as <see cref="End"/> stops it without ending: every
    /// step in flight and its child run are cancelled, every open wait withdrawn, every active parallel or chain's branches
    /// cancelled without deciding its join, and nothing else entered. Returns the steps and waits it stopped, in that order.
    /// </summary>
    public List<string> MoveTo(string target, bool cleanUp)
    {
        var stopped = new List<string>();
        foreach (var id in Running().ToList())
        {
            Stop(id);
            stopped.Add(id);
        }

        foreach (var (id, container) in run.State.Containers.Where(c => c.Value.Active))
        {
            container.Active = false;
            for (var i = 0; i < container.Branches.Count; i++)
                if (container.Branches[i] is BranchStatus.Waiting or BranchStatus.Running)
                    container.Branches[i] = BranchStatus.Cancelled;
            run.Trace("cancelled", id, "its branches stop; the join does not decide");
        }

        run.State.Pending.Clear();
        foreach (var wait in run.State.Waits.ToList())
        {
            waits.CloseWaitFor(wait, WaitEnds.Withdrawn);
            stopped.Add(wait.Id);
        }

        run.State.Pending.Add(new Entry(target, cleanUp));
        return stopped;
    }

    public void End(RunStatus status, string stepId, string detail)
    {
        run.State.Status = status;
        run.State.StoppedAt.AddRange(Positions().Concat(run.State.Waits.Select(w => w.StepId)).Append(stepId).Where(id => id.Length > 0).Distinct());
        foreach (var id in run.State.InFlight.ToList())
        {
            run.Trace("cancelled", id);
            Cancel(id);
            LeaveInFlight(id);
        }

        run.State.Pending.Clear();
        foreach (var wait in run.State.Waits.ToList())
            waits.CloseWaitFor(wait, WaitEnds.Withdrawn);
        run.Trace("ended", stepId, $"{status.Name()} ({detail})");
        run.Outbox.Add(new EndRun(status));
    }
}
