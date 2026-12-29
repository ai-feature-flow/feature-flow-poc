using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Validation;

/// <summary>Where routes lead: guarded lists and clean_up targets (check 8), reachability (9) and cycles (10).</summary>
sealed class RouteChecks(Plan plan, DiagnosticBag d)
{
    // ---- Guarded lists (check 8) ---------------------------------------------------------------

    public void CheckGuards()
    {
        var routes = plan.AllSteps.SelectMany(s => s.Routes.Select(r => (r, (string?)s.Id)))
            .Concat(plan.Instances.SelectMany(i => i.Scope.ExitRoutes.Select(r => (r, (string?)i.Id))))
            .Concat(plan.Instances.Select(i => i.Scope).Append(plan.Root)
                .SelectMany(s => s.Document.Defaults.ByClass.Values.Concat(s.Document.Defaults.ByOutcome.Values)).Select(r => (r, (string?)null)));
        foreach (var (route, stepId) in routes)
            CheckGuard(route.Target, route.Outcome, stepId);
    }

    void CheckGuard(RouteTarget target, string outcome, string? stepId)
    {
        if (target is not Guarded g)
            return;
        if (g.Entries.Count == 0)
        {
            d.Add(Checks.RouteTarget, $"the guarded route for '{outcome}' is empty", g.Location, stepId);
            return;
        }

        for (var i = 0; i < g.Entries.Count - 1; i++)
            if (g.Entries[i].When is null)
                d.Add(Checks.RouteTarget, $"the guarded route for '{outcome}' has an entry without 'when' before its last entry", g.Entries[i].Target.Location,
                    stepId);
        if (g.Entries[^1].When is not null)
            d.Add(Checks.RouteTarget, $"the guarded route for '{outcome}' does not end with a fallback (an entry without 'when')",
                g.Entries[^1].Target.Location, stepId);
        foreach (var entry in g.Entries)
            CheckGuard(entry.Target, outcome, stepId);
    }

    // ---- Reachability and cycles (checks 9 and 10) ---------------------------------------------

    /// <summary>
    /// The route graph. Nodes are steps, plus one join node per container that its routes leave from.
    /// Escalations and the engine's <c>attempts_exhausted</c> default are not edges: a person decides
    /// where the run goes next, so they are not a way out of a cycle.
    /// </summary>
    sealed class Graph
    {
        public readonly Dictionary<string, int> Index = [];
        public readonly List<HashSet<int>> Edges = [];
        public const int Terminal = -1;

        public int Node(string name)
        {
            if (Index.TryGetValue(name, out var i))
                return i;
            Index[name] = Edges.Count;
            Edges.Add([]);
            return Edges.Count - 1;
        }

        public IEnumerable<int> Next(int node) => Edges[node].Where(to => to != Terminal);
    }

    readonly Graph graph = BuildGraph(plan);

    static Graph BuildGraph(Plan plan)
    {
        var g = new Graph();
        foreach (var step in plan.AllSteps)
        {
            g.Node(step.Id);
            if (step.Container is not null)
                g.Node(Join(step.Id));
        }

        foreach (var step in plan.AllSteps)
        {
            var from = g.Index[step.Id];
            if (step.Container is { } c)
            {
                foreach (var branch in c.Branches.Where(b => b.Steps.Count > 0))
                    g.Edges[from].Add(g.Index[branch.Steps[0].Id]);
                if (c.Branches.All(b => b.Steps.Count == 0))
                    g.Edges[from].Add(g.Index[Join(step.Id)]);
                from = g.Index[Join(step.Id)];
            }

            foreach (var route in step.ResolvedRoutes.Where(r => r.Source != RouteSource.EngineDefault))
                foreach (var to in Targets(route.Target, g))
                    g.Edges[from].Add(to);

            // A step reachable only through plan.expand's target or on_other counts as reachable.
            if (step.Descriptor?.Handling == ActionHandling.Expand && step.With is { } with)
                foreach (var key in new[] { "target", "on_other" })
                    if (with[key].ScalarText() is { } local && plan.FindStep(local, step.Scope) is { } target)
                        g.Edges[g.Index[step.Id]].Add(g.Index[target.Id]);
        }

        return g;
    }

    static string Join(string containerId) => containerId + " (join)";

    /// <summary>
    /// Check 8: a <c>clean_up</c> route resets the work branch to where its target step started; a decision touches no
    /// repository and records no start, so a <c>clean_up</c> aimed at one is refused. Route to the step after the
    /// decision instead. A container target resets to where its first step started.
    /// </summary>
    public void CheckCleanUpTargets()
    {
        IEnumerable<ResolvedStep> CleanUps(Resolved target) => target switch
        {
            ResolvedStep { CleanUp: true } s => [s],
            ResolvedGuarded guarded => guarded.Entries.SelectMany(e => CleanUps(e.Target)),
            _ => [],
        };
        foreach (var step in plan.AllSteps)
            foreach (var route in step.ResolvedRoutes)
                foreach (var target in CleanUps(route.Target))
                    if (plan.StepById(target.StepId) is { Form: StepForm.Decision })
                        d.Add(Checks.RouteTarget,
                            $"the route for '{route.Outcome}' resets the work branch for decision {target.StepId} with clean_up; a decision touches no " +
                            "repository, so route to the step after it",
                            step.Location, step.Id);
    }

    static IEnumerable<int> Targets(Resolved target, Graph g) => target switch
    {
        ResolvedStep s when g.Index.TryGetValue(s.StepId, out var i) => [i],
        ResolvedBranchEnd b when g.Index.TryGetValue(Join(b.ContainerId), out var j) => [j],
        ResolvedEnd or ResolvedExit => [Graph.Terminal],
        ResolvedGuarded guarded => guarded.Entries.SelectMany(e => Targets(e.Target, g)),
        _ => [],
    };

    public void CheckReachability()
    {
        if (plan.Steps.Count == 0)
            return;
        var seen = Reach([graph.Index[plan.Steps[0].Id]], graph.Next).ToHashSet();
        foreach (var step in plan.AllSteps.Where(s => !seen.Contains(graph.Index[s.Id])))
            d.Add(Checks.Reachable, "no route reaches this step from the first step", step.Location, step.Id);
    }

    public void CheckCycles()
    {
        // A node gets out when it ends the run, only escalates, or leads to a node that gets out. Any other leads to a cycle with no route out.
        var nodes = Enumerable.Range(0, graph.Edges.Count).ToList();
        var into = nodes.SelectMany(from => graph.Edges[from].Select(to => (From: from, To: to))).ToLookup(e => e.To, e => e.From);
        var done = Reach(nodes.Where(n => graph.Edges[n].Count == 0).Append(Graph.Terminal), n => into[n]).ToHashSet();
        foreach (var node in Reach(nodes, graph.Next))
        {
            if (done.Contains(node))
                continue;
            // The node is on the cycle, not on the way to it, when everything it leads to leads back to it.
            var cycle = Reach(graph.Next(node), graph.Next);
            if (!cycle.All(n => Reach(graph.Next(n), graph.Next).Contains(node)))
                continue;
            done.UnionWith(cycle);
            var steps = plan.AllSteps.Where(s => cycle.Contains(graph.Index[s.Id])).DistinctBy(s => s.Id).ToList();
            d.Add(Checks.CycleExit,
                $"the cycle {string.Join(" -> ", steps.Select(s => s.Id))} has no route out: every outcome stays in it or escalates",
                steps[0].Location, steps[0].Id);
        }
    }

    /// <summary>The nodes reached from <paramref name="starts"/>, themselves included, depth first in the order of the edges.</summary>
    static List<int> Reach(IEnumerable<int> starts, Func<int, IEnumerable<int>> next)
    {
        var seen = new HashSet<int>();
        var reached = new List<int>();
        var stack = new Stack<int>(starts.Reverse());
        while (stack.TryPop(out var node))
        {
            if (!seen.Add(node))
                continue;
            reached.Add(node);
            foreach (var to in next(node).Reverse())
                stack.Push(to);
        }

        return reached;
    }
}
