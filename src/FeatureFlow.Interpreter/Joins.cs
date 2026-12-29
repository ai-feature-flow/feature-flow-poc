using FeatureFlow.Model;
using FeatureFlow.Model.Plans;

namespace FeatureFlow.Interpreter;

/// <summary>
/// Parallels and chains (docs/03 section 8): which branches start, what a branch's end means for the join, and running a branch of a
/// decided join again.
/// </summary>
internal sealed class Joins(RunData run, RunPosition position)
{
    /// <summary>Enters a parallel or chain and starts its first branches. Returns the join's outcome when it decided at once, else null.</summary>
    public string? EnterContainer(Step step, bool cleanUp = false)
    {
        var container = step.Container!;
        var record = run.Record(step.Id);
        record.MoveAside();
        record.Executions++;
        record.Current = new Execution { Number = record.Executions };
        var state = new ContainerRecord
        {
            BranchIndexes = container.Branches.Select(b => b.Index).ToList(),
            Branches = container.Branches.Select(_ => BranchStatus.Waiting).ToList(),
        };
        run.State.Containers[step.Id] = state;
        run.Trace("entered", step.Id, $"{container.Branches.Count} branch(es), {(step.Form == StepForm.Chain ? "chain" : $"join {container.Join}")}");
        if (container.Branches.Count == 0)
        {
            // A parallel with no branches completes at once (docs/03 section 10.4).
            return Join(step, state, "completed");
        }

        return StartWaitingBranches(step, state, cleanUp);
    }

    string? StartWaitingBranches(Step step, ContainerRecord state, bool cleanUpFirst = false)
    {
        var container = step.Container!;
        var limit = step.Form == StepForm.Chain ? 1 : container.MaxConcurrency ?? long.MaxValue;
        for (var i = 0; i < state.Branches.Count; i++)
        {
            if (state.Branches.Count(b => b == BranchStatus.Running) >= limit)
                return null;
            if (state.Branches[i] != BranchStatus.Waiting)
                continue;
            if (step.Form == StepForm.Chain && state.Branches.Take(i).Any(b => b != BranchStatus.Succeeded))
                return null;
            if (container.DependenciesOf(i).Any(on => state.Branches[on] != BranchStatus.Succeeded))
                continue;
            state.Branches[i] = BranchStatus.Running;
            var branch = container.Branches[i];
            if (branch.Steps.Count == 0)
                return BranchEnded(step, i, OutcomeClass.Success);

            run.State.Pending.Add(new Entry(branch.Steps[0].Id, cleanUpFirst));
            cleanUpFirst = false;
        }

        return null;
    }

    /// <summary>A branch ended with a class: the join decides, or the branches that may start now do. Returns the join's outcome once decided, else null.</summary>
    public string? BranchEnded(Step container, int index, OutcomeClass cls)
    {
        if (!run.State.Containers.TryGetValue(container.Id, out var state) || !state.Active || index < 0)
            return null;
        state.Branches[index] = cls == OutcomeClass.Success ? BranchStatus.Succeeded : BranchStatus.Failed;
        run.Trace("branch_ended", container.Id, $"branch {index}: {cls.Name()}");
        if (container.Form == StepForm.Chain)
        {
            var open = state.Branches.Count(b => b is BranchStatus.Waiting or BranchStatus.Running);
            // A chain: success goes on to the next item; anything else ends it (docs/03 section 8.2).
            if (cls != OutcomeClass.Success)
                return Join(container, state, "any_failed");
            return open == 0 ? Join(container, state, "completed") : StartWaitingBranches(container, state);
        }

        return DecideJoin(container, state);
    }

    /// <summary>A parallel's join on its branches as they stand: decided, or the waiting branches started.</summary>
    string? DecideJoin(Step container, ContainerRecord state)
    {
        CancelBlocked(container, state);
        var join = container.Container!.Join;
        var succeeded = state.Branches.Count(b => b == BranchStatus.Succeeded);
        var open = state.Branches.Count(b => b is BranchStatus.Waiting or BranchStatus.Running);
        var needed = join switch
        {
            "all" => state.Branches.Count,
            "any" => 1,
            _ => int.Parse(join, System.Globalization.CultureInfo.InvariantCulture),
        };
        if (join == "all")
            return open == 0
                ? Join(container, state, succeeded == state.Branches.Count ? "completed" : "any_failed")
                : StartWaitingBranches(container, state);
        if (succeeded >= needed)
            return Join(container, state, "completed");
        return succeeded + open < needed ? Join(container, state, "any_failed") : StartWaitingBranches(container, state);
    }

    /// <summary>
    /// A waiting branch whose dependency ended without success, or was itself held back, does not start (docs/03 section 8.1):
    /// it is cancelled, so the join counts it as not succeeded. Running the dependency again lets it wait again (<see cref="Reopen"/>).
    /// </summary>
    void CancelBlocked(Step container, ContainerRecord state)
    {
        for (var changed = true; changed;)
        {
            changed = false;
            for (var i = 0; i < state.Branches.Count; i++)
            {
                if (state.Branches[i] != BranchStatus.Waiting
                    || container.Container!.DependenciesOf(i).Where(on => state.Branches[on] is BranchStatus.Failed or BranchStatus.Cancelled).ToList() is not { Count: > 0 } blocking)
                    continue;
                state.Branches[i] = BranchStatus.Cancelled;
                changed = true;
                run.Trace("branch_blocked", container.Id, $"branch {i} does not start: it depends on branch {string.Join(", ", blocking)}, which did not succeed");
            }
        }
    }

    /// <summary>The join has decided <paramref name="outcome"/>: what is left of the branches stops. Returns the outcome, for the caller to route.</summary>
    string Join(Step container, ContainerRecord state, string outcome)
    {
        state.Active = false;
        for (var i = 0; i < state.Branches.Count; i++)
            if (state.Branches[i] is BranchStatus.Waiting or BranchStatus.Running)
                state.Branches[i] = BranchStatus.Cancelled;
        position.CancelWithin(container.Id);
        return outcome;
    }

    /// <summary>
    /// A step inside a <c>parallel</c> or chain whose join has decided is entered from outside (a recovery's go to, a
    /// skip): its branch runs again and the join decides again when it ends, so the run continues from the join's routes
    /// rather than ending incomplete (m6-results follow-up 3). What its failure held back waits again: a chain's later items,
    /// and the branches of a <c>parallel</c> that depend on it.
    /// </summary>
    public void Reopen(Step step)
    {
        for (var lane = step.Lane; lane.Length > 0;)
        {
            var owner = lane[..lane.LastIndexOf('#')];
            if (run.StepById(owner) is { Container: not null } container && run.State.Containers.TryGetValue(owner, out var state) && !state.Active
                && run.BranchOf(step, owner) is { } index and >= 0)
            {
                state.Active = true;
                state.Branches[index] = BranchStatus.Running;
                var open = new HashSet<int> { index };
                for (var before = 0; before < open.Count;)
                {
                    before = open.Count;
                    for (var i = 0; i < state.Branches.Count; i++)
                        if (state.Branches[i] == BranchStatus.Cancelled
                            && (container.Form == StepForm.Chain ? i > index : container.Container.DependenciesOf(i).Any(open.Contains)))
                        {
                            state.Branches[i] = BranchStatus.Waiting;
                            open.Add(i);
                        }
                }

                run.Trace("reopened", owner, $"branch {index} runs again from {step.Id}; the join decides again");
            }

            lane = run.StepById(owner)?.Lane ?? "";
        }
    }

    /// <summary>
    /// Resumes a parallel an expansion changed, or a parallel or chain a restart enters, as a go to its branches does
    /// (<see cref="Reopen"/>): only the branches that have not ended with class <c>success</c> run, new ones included; a
    /// succeeded branch keeps its outcome for the join, which decides again. A parallel still running goes on: its join
    /// decides as it would have.
    /// </summary>
    public string? ResumeUnfinished(Step container, string why)
    {
        var before = run.State.Containers[container.Id];
        if (before.Active)
            return null;
        var succeeded = new HashSet<int>(before.BranchIndexes.Where((_, i) => before.Branches[i] == BranchStatus.Succeeded));
        var branches = container.Container!.Branches;
        var state = new ContainerRecord
        {
            BranchIndexes = branches.Select(b => b.Index).ToList(),
            Branches = branches.Select(b => succeeded.Contains(b.Index) ? BranchStatus.Succeeded : BranchStatus.Waiting).ToList(),
        };
        run.State.Containers[container.Id] = state;
        run.Trace("reopened", container.Id,
            $"{why}: {state.Branches.Count(b => b == BranchStatus.Waiting)} branch(es) run, {state.Branches.Count(b => b == BranchStatus.Succeeded)} succeeded kept; the join decides again");
        return DecideJoin(container, state);
    }
}
