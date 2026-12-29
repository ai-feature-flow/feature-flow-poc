using FeatureFlow.Model.Plans;

namespace FeatureFlow.Interpreter;

/// <summary>
/// Which steps are protected content, and which of them a move, a skip or a patch would leave unrun.
/// </summary>
internal sealed class ProtectedSteps(RunData run, RunPosition position)
{
    /// <summary>
    /// Whether a step is protected content: protected itself (the loader marks a step in a protected fragment so), or inside a
    /// protected parallel or chain.
    /// </summary>
    public static bool InsideProtected(Plan plan, Step step) =>
        step.Protected || ContainersOf(step).Any(id => plan.AllSteps.FirstOrDefault(s => s.Id == id) is { Protected: true });

    /// <summary>The parallels and chains a step is inside, innermost first.</summary>
    static IEnumerable<string> ContainersOf(Step step)
    {
        for (var scope = step.Scope; scope is not null; scope = scope.Parent)
            if (scope.ContainerId is { } id)
                yield return id;
    }

    /// <summary>The protected steps inside a parallel or chain that skipping it leaves unrun: all but those a person skipped already.</summary>
    public List<string> ProtectedInside(Step step) =>
        run.Plan.AllSteps.Where(x => x.Protected && !run.State.Skips.ContainsKey(x.Id) && ContainersOf(x).Contains(step.Id)).Select(x => x.Id).ToList();

    /// <summary>
    /// The protected steps a plan still runs from <paramref name="starts"/>: one it is at, or one on every path to
    /// <c>end: completed</c>. A step a person skipped does not count. With <paramref name="inside"/>, the unmarked steps inside a
    /// protected parallel or chain count too: a patch may pass one from within, while a move names the parallel or chain.
    /// </summary>
    public List<string> StillToRun(Plan plan, IReadOnlyCollection<string> starts, bool inside = false) =>
        plan.AllSteps.Where(s => (inside ? InsideProtected(plan, s) : s.Protected) && !run.State.Skips.ContainsKey(s.Id)
                && (starts.Contains(s.Id) || !Completes(plan, starts, s.Id)))
            .Select(s => s.Id).ToList();

    /// <summary>
    /// Whether the run can reach <c>end: completed</c> from <paramref name="starts"/> without running <paramref name="avoid"/>.
    /// A parallel leads to each of its branches; a branch's end leads on to its parallel's routes. Escalations lead nowhere: a
    /// person decides what happens next.
    /// </summary>
    static bool Completes(Plan plan, IEnumerable<string> starts, string avoid)
    {
        const string After = "\u0000after:";
        var steps = plan.AllSteps.GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(starts.Where(steps.ContainsKey));
        while (queue.TryDequeue(out var id))
        {
            if (id == avoid || !seen.Add(id))
                continue;
            IEnumerable<Resolved> next;
            if (id.StartsWith(After, StringComparison.Ordinal))
                next = steps[id[After.Length..]].ResolvedRoutes.Select(r => r.Target);
            else if (steps[id].Container is { } container && container.Branches.Any(b => b.Steps.Count > 0))
            {
                foreach (var branch in container.Branches)
                    queue.Enqueue(branch.Steps.Count > 0 ? branch.Steps[0].Id : After + id);
                continue;
            }
            else
                next = steps[id].ResolvedRoutes.Select(r => r.Target);

            foreach (var target in next.SelectMany(Leaves))
                switch (target)
                {
                    case ResolvedEnd { Status: "completed" }:
                        return true;
                    case ResolvedStep to:
                        queue.Enqueue(to.StepId);
                        break;
                    case ResolvedBranchEnd branchEnd:
                        queue.Enqueue(After + branchEnd.ContainerId);
                        break;
                }
        }

        return false;
    }

    static IEnumerable<Resolved> Leaves(Resolved target) => target is ResolvedGuarded g ? g.Entries.SelectMany(e => Leaves(e.Target)) : [target];

    /// <summary>
    /// The protected steps a move to <paramref name="target"/> leaves unrun: a skip of each, which needs <c>skip_protected</c>.
    /// <paramref name="stopped"/> are the positions the run leaves: the answered wait's step at an intervention, every position
    /// for a go to on a live run.
    /// </summary>
    public IEnumerable<string> Bypassed(IReadOnlyCollection<string> stopped, string target)
    {
        var before = position.Positions();
        var after = before.Where(id => !stopped.Contains(id)).Append(target).ToList();
        return StillToRun(run.Plan, before).Except(StillToRun(run.Plan, after));
    }

    /// <summary>
    /// Notes on the timeline each protected step a move leaves unrun, as the person confirmed, and returns them. A move that
    /// needed no confirming (a restart at the first step) skips none.
    /// </summary>
    public List<string> PassOver(IReadOnlyCollection<string> stopped, string target, IReadOnlyList<string>? confirmed)
    {
        var skipped = Bypassed(stopped, target).Intersect(confirmed ?? []).ToList();
        foreach (var id in skipped)
            run.Trace("passed_over", id, $"the run went on to {target}");
        return skipped;
    }
}
