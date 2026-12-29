using FeatureFlow.Model;
using FeatureFlow.Model.Plans;

namespace FeatureFlow.Validation;

/// <summary>The plan as a whole: step ids (check 3), the branches of a parallel (39) and its size (17).</summary>
sealed class StructureChecks(Plan plan, DiagnosticBag d)
{
    /// <summary>A step carries about 500 bytes of state, measured, so 1 MB is about 2,000 steps.</summary>
    const int MaxSteps = 2000;

    const int BytesPerStep = 500;

    // ---- Step ids (check 3) -------------------------------------------------------------------

    public void CheckIds()
    {
        var seen = new Dictionary<string, SourceLocation>();
        foreach (var (id, location) in plan.AllSteps.Select(s => (s.Id, s.Location)).Concat(plan.Instances.Select(i => (i.Id, i.Location))))
            if (!seen.TryAdd(id, location))
                d.Add(Checks.DuplicateId, $"step id '{id}' is used more than once (first at {seen[id]})", location, id);
    }

    // ---- Branch dependencies (check 39) -------------------------------------------------------

    /// <summary>
    /// <c>depends_on</c> is a branch's of a <c>parallel</c> and names other branches of it, each name one branch's, with no
    /// cycle: otherwise a branch would wait for something that never comes.
    /// </summary>
    public void CheckBranchDependencies()
    {
        var checkedSteps = new HashSet<string>(StringComparer.Ordinal);
        foreach (var container in plan.AllSteps.Where(s => s.Container is { Mode: "parallel", FromForEach: false }))
        {
            var branches = container.Container!.Branches.Where(b => b.Steps.Count > 0).Select(b => b.Steps[0]).ToList();
            checkedSteps.UnionWith(branches.Select(b => b.Id));
            var unnamed = false;
            foreach (var step in branches)
                foreach (var name in step.DependsOn)
                    if (branches.Count(b => b.Name == name) is var count and not 1)
                    {
                        unnamed = true;
                        d.Add(Checks.BranchDependencies,
                            $"depends_on names '{name}', which is the name of {(count == 0 ? "no branch" : $"{count} branches")} of {container.Id}",
                            step.Location, step.Id);
                    }

            if (unnamed)
                continue;
            // Branches that depend on none left are taken away until no more can be; what stays is on a cycle, or behind one.
            var left = branches;
            for (var before = -1; before != left.Count;)
            {
                before = left.Count;
                left = left.Where(b => b.DependsOn.Any(name => left.Any(l => l.Name == name))).ToList();
            }

            if (left.Count > 0)
                d.Add(Checks.BranchDependencies, $"depends_on forms a cycle among the branches of {container.Id}: {string.Join(", ", left.Select(b => b.Id))}",
                    left[0].Location, left[0].Id);
        }

        foreach (var step in plan.AllSteps.Where(s => s.DependsOn.Count > 0 && !checkedSteps.Contains(s.Id)))
            d.Add(Checks.BranchDependencies, "depends_on is only for a branch of a parallel", step.Location, step.Id);
    }

    // ---- Plan size (check 17) ------------------------------------------------------------------

    public void CheckSize()
    {
        var count = plan.AllSteps.Count();
        if (count > MaxSteps)
            d.Add(Checks.PlanSize,
                $"the plan has {count} steps, about {count * BytesPerStep / 1024} KB of carried state; the limit is {MaxSteps} steps (1 MB). Split the work " +
                "into child runs",
                new SourceLocation(plan.Document.File, 1, 1));
    }
}
