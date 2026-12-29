using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Validation;

/// <summary>Where routes lead: guarded lists and clean_up targets (check 8), reachability (9) and cycles (10).</summary>
sealed class RouteChecks(Plan plan, DiagnosticBag d)
{
    // ---- Check 8: guarded lists ----------------------------------------------------------------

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
                d.Add(Checks.RouteTarget, $"the guarded route for '{outcome}' has an entry without 'when' before its last entry", g.Entries[i].Target.Location, stepId);
        if (g.Entries[^1].When is not null)
            d.Add(Checks.RouteTarget, $"the guarded route for '{outcome}' does not end with a fallback (an entry without 'when')", g.Entries[^1].Target.Location, stepId);
        foreach (var entry in g.Entries)
            CheckGuard(entry.Target, outcome, stepId);
    }

    // ---- Checks 9 and 10 -----------------------------------------------------------------------

    /// <summary>
    /// The route graph. Nodes are steps, plus one join node per container that its routes leave from.
    /// Escalations and the engine's <c>attempts_exhausted</c> default are not edges: a person decides
    /// where the run goes next, so they are not a way out of a cycle.
    /// </summary>
    sealed class Graph
    {
        public readonly List<string> Names = [];
        public readonly Dictionary<string, int> Index = [];
        public readonly List<HashSet<int>> Edges = [];
        public const int Terminal = -1;

        public int Node(string name)
        {
            if (Index.TryGetValue(name, out var i))
                return i;
            Index[name] = Names.Count;
            Names.Add(name);
            Edges.Add([]);
            return Names.Count - 1;
        }
    }

    Graph BuildGraph()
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

            // A step reachable only through plan.expand's target or on_other counts as reachable (docs/09 section 2.2).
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
    /// repository and records no start, so a <c>clean_up</c> aimed at one is refused (re-check R3). Route to the step
    /// after the decision instead. A container target resets to where its first step started.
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
                        d.Add(Checks.RouteTarget, $"the route for '{route.Outcome}' resets the work branch for decision {target.StepId} with clean_up; a decision touches no repository, so route to the step after it",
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
        var g = BuildGraph();
        var seen = new HashSet<int> { g.Index[plan.Steps[0].Id] };
        var queue = new Queue<int>(seen);
        while (queue.Count > 0)
            foreach (var next in g.Edges[queue.Dequeue()].Where(n => n >= 0 && seen.Add(n)))
                queue.Enqueue(next);

        foreach (var step in plan.AllSteps.Where(s => !seen.Contains(g.Index[s.Id])))
            d.Add(Checks.Reachable, "no route reaches this step from the first step", step.Location, step.Id);
    }

    public void CheckCycles()
    {
        var g = BuildGraph();
        foreach (var component in StronglyConnected(g))
        {
            var cyclic = component.Count > 1 || g.Edges[component[0]].Contains(component[0]);
            if (!cyclic)
                continue;
            var members = component.ToHashSet();
            if (component.Any(n => g.Edges[n].Any(t => !members.Contains(t))))
                continue;
            var steps = component.Select(n => g.Names[n]).Where(id => plan.StepById(id) is not null).OrderBy(id => Order(id)).ToList();
            var first = plan.StepById(steps[0])!;
            d.Add(Checks.CycleExit,
                $"the cycle {string.Join(" -> ", steps)} has no route out: every outcome stays in it or escalates",
                first.Location, first.Id);
        }
    }

    int Order(string id) => plan.AllSteps.Select((s, i) => (s, i)).First(x => x.s.Id == id).i;

    /// <summary>Tarjan's algorithm, iterative.</summary>
    static List<List<int>> StronglyConnected(Graph g)
    {
        var n = g.Names.Count;
        var index = new int[n];
        var low = new int[n];
        var onStack = new bool[n];
        Array.Fill(index, -1);
        var stack = new Stack<int>();
        var result = new List<List<int>>();
        var counter = 0;
        for (var start = 0; start < n; start++)
        {
            if (index[start] >= 0)
                continue;
            var work = new Stack<(int Node, IEnumerator<int> Next)>();
            index[start] = low[start] = counter++;
            stack.Push(start);
            onStack[start] = true;
            work.Push((start, g.Edges[start].Where(t => t >= 0).GetEnumerator()));
            while (work.Count > 0)
            {
                var (v, it) = work.Peek();
                if (it.MoveNext())
                {
                    var w = it.Current;
                    if (index[w] < 0)
                    {
                        index[w] = low[w] = counter++;
                        stack.Push(w);
                        onStack[w] = true;
                        work.Push((w, g.Edges[w].Where(t => t >= 0).GetEnumerator()));
                    }
                    else if (onStack[w])
                        low[v] = Math.Min(low[v], index[w]);
                }
                else
                {
                    work.Pop();
                    if (work.Count > 0)
                        low[work.Peek().Node] = Math.Min(low[work.Peek().Node], low[v]);
                    if (low[v] == index[v])
                    {
                        var component = new List<int>();
                        int w;
                        do
                        {
                            w = stack.Pop();
                            onStack[w] = false;
                            component.Add(w);
                        } while (w != v);
                        result.Add(component);
                    }
                }
            }
        }

        return result;
    }
}
