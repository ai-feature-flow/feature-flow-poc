using FeatureFlow.Model.Plans;

namespace FeatureFlow.Library;

/// <summary>
/// Where each step of the plan being loaded is: its lane and position, and which steps each fragment instance covers.
/// Expansion fills it, patches change it, and routes are resolved from it.
/// </summary>
sealed class PlanLayout
{
    /// <summary>Each lane (the top level, or one branch) in order, for "next step" routing.</summary>
    public Dictionary<string, List<Step>> Lanes { get; } = [];

    /// <summary>Each fragment instance's lane and its first and last positions in it.</summary>
    public Dictionary<string, (string Lane, int First, int Last)> InstanceSpans { get; } = [];

    public Dictionary<string, Step> StepsById { get; } = [];

    /// <summary>Replaced step ids to their replacements: a route to the old id reaches the new step.</summary>
    public Dictionary<string, string> Aliases { get; } = [];

    public void Add(Step step, List<Step> lane, string laneId)
    {
        step.Lane = laneId;
        step.LaneIndex = lane.Count;
        lane.Add(step);
        StepsById.TryAdd(step.Id, step);
    }

    /// <summary>Inserts a step into a lane, keeping lane positions and fragment spans in step.</summary>
    public void Splice(Step step, string laneId, int index)
    {
        var lane = Lanes[laneId];
        lane.Insert(index, step);
        step.Lane = laneId;
        Renumber(lane);
        StepsById[step.Id] = StepsById.GetValueOrDefault(step.Id) ?? step;
        foreach (var (key, span) in InstanceSpans.ToList())
        {
            if (span.Lane != laneId)
                continue;
            if (Within(step.Scope, key))
                InstanceSpans[key] = (span.Lane, Math.Min(span.First, index), span.Last + 1);
            else if (span.First >= index)
                InstanceSpans[key] = (span.Lane, span.First + 1, span.Last + 1);
        }
    }

    public void RemoveAt(string laneId, int index)
    {
        var lane = Lanes[laneId];
        var removed = lane[index];
        lane.RemoveAt(index);
        Renumber(lane);
        foreach (var step in Walk([removed]))
            StepsById.Remove(step.Id);
        foreach (var (key, span) in InstanceSpans.ToList())
        {
            if (span.Lane != laneId)
                continue;
            if (span.First > index)
                InstanceSpans[key] = (span.Lane, span.First - 1, span.Last - 1);
            else if (span.Last >= index)
                InstanceSpans[key] = (span.Lane, span.First, span.Last - 1);
        }
    }

    static void Renumber(List<Step> lane)
    {
        for (var i = 0; i < lane.Count; i++)
            lane[i].LaneIndex = i;
    }

    static bool Within(Scope scope, string useId)
    {
        for (var s = scope; s is not null; s = s.Parent)
            if (s.Kind == ScopeKind.Fragment && s.UseId == useId)
                return true;
        return false;
    }

    /// <summary>A step id or fragment use id written in <paramref name="scope"/>, as a full step id.</summary>
    public string? FindStep(string id, Scope scope)
    {
        var full = scope.Prefix + id;
        if (StepsById.ContainsKey(full))
            return full;
        if (Aliases.TryGetValue(full, out var replacement))
            return replacement;
        if (InstanceSpans.TryGetValue(full, out var span) && span.Last >= span.First)
            return Lanes[span.Lane][span.First].Id;
        return null;
    }

    public static IEnumerable<Step> Walk(IEnumerable<Step> steps)
    {
        foreach (var step in steps)
        {
            yield return step;
            if (step.Container is { } c)
                foreach (var inner in Walk(c.Branches.SelectMany(b => b.Steps)))
                    yield return inner;
        }
    }
}
