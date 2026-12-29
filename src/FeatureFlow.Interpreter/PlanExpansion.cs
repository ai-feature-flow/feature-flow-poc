using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Interpreter;

/// <summary>
/// <c>plan.expand</c> as a deterministic patch: each item of a list becomes a step,
/// added as a branch of the target <c>parallel</c> or chained after the target. No agent is involved, so the
/// same list always gives the same patch.
/// </summary>
public static class PlanExpansion
{
    public const int MaxItems = 500;

    /// <summary>
    /// Builds the patch for a <c>plan.expand</c> step from its list's items, against the core's current revision, with the
    /// <paramref name="inputs"/> as they passed their check at step start (<see cref="RunCore.StepSpec"/>), so what was checked is
    /// what is used. <c>step</c> is taken as written, since its expressions and <c>$.</c> paths belong to the steps it makes.
    /// </summary>
    public static (PatchDocument? Patch, string? Error) Build(
        RunCore core, string stepId, IReadOnlyDictionary<string, object?> inputs, IReadOnlyList<YNode> items)
    {
        if (core.StepById(stepId) is not { Descriptor.Handling: ActionHandling.Expand, With: { } with } step)
            return (null, $"{stepId} is not a plan.expand step with inputs");
        if (items.Count > MaxItems)
            return (null, $"the list has {items.Count} items; plan.expand takes at most {MaxItems}");

        var shape = inputs.GetValueOrDefault("shape") as string ?? "parallel";
        var targetText = inputs.GetValueOrDefault("target") as string;
        var stepTemplate = with["step"] as YMap;
        if (targetText is null || stepTemplate is null)
            return (null, $"{stepId}: plan.expand needs target and step");
        if (core.Plan.FindStep(targetText, step.Scope) is not { } target)
            return (null, $"{stepId}: target '{targetText}' is not a step");
        var onOther = inputs.GetValueOrDefault("on_other") as string;
        if (shape == "chain" && onOther is null)
            return (null, $"{stepId}: a chain needs on_other");

        var mapped = new List<YMap>();
        for (var i = 0; i < items.Count; i++)
        {
            var (map, error) = Substitute(stepTemplate, items[i]);
            if (error is not null)
                return (null, $"{stepId}: item {i}: {error}");
            mapped.Add(new YMap(((YMap)map!).Entries.Where(e => e.Key.Text != "id").ToList(), map.Location));
        }

        // A parallel that earlier expansions filled is expanded again: an item already expanded is kept,
        // a new or changed one added at the next free index, and a branch no item matches removed.
        var expandedBefore = shape == "parallel" ? Expanded(core, target) : [];
        var kept = new List<string>();
        var removed = new List<string>();
        var adding = mapped;
        if (expandedBefore.Count > 0)
        {
            var unmatched = new List<YMap>();
            var open = expandedBefore.ToList();
            foreach (var map in mapped)
            {
                var text = YamlWriter.Write(map);
                var at = open.FindIndex(b => b.Text == text);
                if (at < 0)
                {
                    unmatched.Add(map);
                    continue;
                }

                kept.Add(open[at].StepId);
                open.RemoveAt(at);
            }

            adding = unmatched;
            // A branch that is running or waiting is left for a person.
            removed.AddRange(open.Select(b => b.StepId).Where(id => !core.IsBusy(id)));
        }

        var changes = new List<PatchOp>();
        var previous = target.Id;
        string? first = null;
        var next = shape == "parallel" ? NextFreeIndex(core, target) : 0;
        foreach (var map in adding)
        {
            var localId = $"{target.LocalId}_{next++}";
            var entries = new List<KeyValuePair<YScalar, YNode>> { new(new YScalar("id", true, map.Location), new YScalar(localId, true, map.Location)) };
            entries.AddRange(map.Entries);
            var stepMap = new YMap(entries, map.Location);
            var fullId = target.Scope.Prefix + localId;
            first ??= fullId;
            changes.Add(shape == "chain"
                ? new PatchOp("chain", previous, step.Location, Step: stepMap, OnOther: onOther)
                : new PatchOp("add_branch", target.Id, step.Location, Step: stepMap));
            previous = fullId;
        }

        // Added before removed, so a new branch never takes the place of one removed (Branch.Index).
        changes.AddRange(removed.Select(id => new PatchOp("remove_branch", target.Id, step.Location, Branch: id)));

        var expanded = step.ResolvedRoutes.FirstOrDefault(r => r.Outcome == "expanded")?.Target as ResolvedStep;
        var resumeAt = shape == "chain" && target.Id == step.Id
            ? first ?? expanded?.StepId
            : shape == "parallel" ? target.Id : expanded?.StepId ?? target.Id;
        var reason = $"plan.expand of {items.Count} item(s)";
        if (expandedBefore.Count > 0)
            reason += $": kept {Names(kept)}; "
                + $"added {Names(changes.Where(c => c.Op == "add_branch").Select(c => target.Scope.Prefix + c.Step!["id"].ScalarText()))}; "
                + $"removed {Names(removed)}";
        var patch = new PatchDocument(core.Run.Id, new Proposer("engine", step.Id), reason, core.State.Revision, resumeAt, changes, step.Location);
        return (patch, null);
    }

    static string Names(IEnumerable<string> ids) => ids.ToList() is { Count: > 0 } list ? string.Join(", ", list) : "none";

    /// <summary>
    /// The branches of a parallel that an engine's <c>add_branch</c> made (an earlier <c>plan.expand</c>), each with its step as
    /// the expansion wrote it, less its id: what an item now must equal to be the same item. Branches written in the template
    /// are not an expansion's.
    /// </summary>
    static List<(string StepId, string Text)> Expanded(RunCore core, Step target)
    {
        var written = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var op in core.State.Patches.Where(p => p.ProposedBy.Type == "engine").SelectMany(p => p.Changes))
            if (op is { Op: "add_branch", Step: { } map } && op.Target == target.Id && map["id"].ScalarText() is { } id)
                written[target.Scope.Prefix + id] = YamlWriter.Write(new YMap(map.Entries.Where(e => e.Key.Text != "id").ToList(), map.Location));
        return target.Container!.Branches.Where(b => b.Steps.Count > 0 && written.ContainsKey(b.Steps[0].Id))
            .Select(b => (b.Steps[0].Id, written[b.Steps[0].Id])).ToList();
    }

    /// <summary>
    /// The first index whose step id <c>&lt;target&gt;_&lt;index&gt;</c> this run has never used: one more than the highest so far,
    /// so a removed branch's id is not used again for another step, which the patch's checks refuse. 0 on a first expansion.
    /// </summary>
    static int NextFreeIndex(RunCore core, Step target)
    {
        var prefix = $"{target.Scope.Prefix}{target.LocalId}_";
        var used = core.State.IdHistory.Where(id => id.StartsWith(prefix, StringComparison.Ordinal))
            .Select(id => int.TryParse(id[prefix.Length..], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : -1)
            .DefaultIfEmpty(-1).Max();
        return used + 1;
    }

    /// <summary>
    /// Replaces each string <c>$.field</c> or <c>$.a.b</c> in the step with the item's value at that path. A path ending in
    /// <c>?</c> is optional: a map entry whose optional path the item lacks is left out.
    /// </summary>
    static (YNode? Node, string? Error) Substitute(YNode node, YNode item)
    {
        switch (node)
        {
            case YScalar s when !s.IsNull && s.Text.StartsWith("$.", StringComparison.Ordinal):
                YNode? value = item;
                foreach (var part in s.Text[2..].TrimEnd('?').Split('.'))
                    value = (value as YMap)?[part];
                return value is null ? (null, $"the item has no field {s.Text}") : (value, null);
            case YMap m:
                var entries = new List<KeyValuePair<YScalar, YNode>>();
                foreach (var (key, value2) in m.Entries)
                {
                    if (value2 is YScalar { IsNull: false } optional && optional.Text.StartsWith("$.", StringComparison.Ordinal) && optional.Text.EndsWith('?')
                        && Substitute(optional, item).Error is not null)
                        continue;
                    var (v, e) = Substitute(value2, item);
                    if (e is not null)
                        return (null, e);
                    entries.Add(new(key, v!));
                }

                return (new YMap(entries, m.Location), null);
            case YSeq q:
                var items = new List<YNode>();
                foreach (var x in q.Items)
                {
                    var (v, e) = Substitute(x, item);
                    if (e is not null)
                        return (null, e);
                    items.Add(v!);
                }

                return (new YSeq(items, q.Location), null);
            default:
                return (node, null);
        }
    }
}
