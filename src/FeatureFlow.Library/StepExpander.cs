using System.Text.RegularExpressions;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Library;

/// <summary>
/// Expands a document's steps into the plan: fragments replaced by their steps with ids prefixed (docs/03 section 11;
/// LOG 62), and <c>for_each</c> expanded into a <c>parallel</c> or a chain (section 8.2).
/// </summary>
sealed partial class StepExpander(LibrarySet libraries, DiagnosticBag d, LoadOptions options, Plan plan, PlanLayout layout, FragmentParameters parameters)
{
    /// <summary>Fragments may nest to a depth of 3 (docs/03 section 11).</summary>
    const int MaxFragmentDepth = 3;

    [GeneratedRegex(@"^params\.([a-z][a-z0-9_]*)$")]
    private static partial Regex ParamPath();

    public void Expand(YSeq entries, Scope scope, List<Step> lane, string laneId)
    {
        foreach (var entry in entries.Items)
            ExpandEntry(entry, scope, lane, laneId, idOverride: null);
    }

    public void ExpandEntry(YNode entry, Scope scope, List<Step> lane, string laneId, string? idOverride)
    {
        if (entry is not YMap map)
        {
            d.Add(Checks.Schema, $"a step must be a map, not {entry.Describe()}", entry.Location);
            return;
        }

        var forms = StepReader.FormKeys.Where(map.Has).ToList();
        if (forms.Count == 0)
        {
            d.Add(Checks.UnknownAction,
                $"unknown construct with keys {string.Join(", ", map.Keys)}: a step needs one of {string.Join(", ", StepReader.FormKeys)}",
                map.Location, map["id"].ScalarText());
            return;
        }

        var r = new MapReader(map, d, "a step", map["id"].ScalarText());
        if (forms.Count > 1)
        {
            r.Error($"a step has exactly one of agent, decision, action, parallel, for_each or use; this one has {string.Join(", ", forms)}", map.Location);
            return;
        }

        string id;
        if (idOverride is not null)
        {
            id = idOverride;
            r.Refuse("id", "a for_each step takes its id from the for_each; remove this id");
        }
        else
        {
            var written = r.String("id", required: true);
            if (written is null)
                return;
            if (written.Contains('.'))
                r.Error($"step id '{written}' contains '.', which is reserved for fragment ids", map["id"]!.Location);
            else if (!StepReader.SnakeCase().IsMatch(written))
                r.Error($"step id '{written}' must be snake_case", map["id"]!.Location);
            id = written;
        }

        var fullId = scope.Prefix + id;
        switch (forms[0])
        {
            case "use":
                ExpandUse(r, id, fullId, scope, lane, laneId, branchRoot: false);
                break;
            case "for_each":
                ExpandForEach(r, id, fullId, scope, lane, laneId);
                break;
            case "parallel":
                ExpandParallel(r, id, fullId, scope, lane, laneId);
                break;
            default:
                var form = forms[0] switch
                {
                    "agent" => StepForm.Agent,
                    "decision" => StepForm.Decision,
                    _ => StepForm.Action,
                };
                var step = StepReader.Read(r, fullId, id, form, scope, d);
                r.Finish();
                step.Source = map;
                layout.Add(step, lane, laneId);
                break;
        }
    }

    void ExpandUse(MapReader r, string id, string fullId, Scope scope, List<Step> lane, string laneId, bool branchRoot)
    {
        var reference = LibraryItemReader.Ref(r.Node("use"), r, "use");
        var bindings = new Dictionary<string, YNode>();
        var withNode = r.Node("with");
        if (withNode is YMap withMap)
            foreach (var (key, value) in withMap.Entries)
                bindings[key.Text] = value;
        else if (withNode is not null and not YScalar { IsNull: true })
            r.Error("with must be a map", withNode.Location);

        var routes = new List<RouteSpec>();
        var routesNode = r.Node("routes");
        if (routesNode is not null && branchRoot)
            d.Add(Checks.ParallelRoutes, "a branch has no routes: its outcome's class is reported to the join (docs/03 section 8.1)", routesNode.Location, fullId);
        else if (MapReader.Of(routesNode, d, "routes", fullId) is { } rr)
            foreach (var (key, value) in rr.Map.Entries)
                if (StepReader.ReadTarget(value, scope, d, fullId, $"route {key.Text}") is { } target)
                    routes.Add(new RouteSpec(key.Text, target, scope, key.Location));

        foreach (var route in routes)
            plan.OtherExpressions.AddRange(StepReader.Guards(route.Target));

        var isProtected = r.Bool("protected") ?? false;
        var tracker = StepReader.ReadTracker(r.Node("tracker"), d, fullId);
        r.String("name");
        r.Finish();
        if (reference is null || reference.Reference is null)
            return;
        if (reference.Reference.Type != "fragments")
        {
            d.Add(Checks.Schema, $"use names a fragment, not {reference.Text}", reference.Location, fullId);
            return;
        }

        var library = libraries.Resolve(reference.Reference);
        if (library is null)
        {
            d.Add(Checks.ReferenceResolves, $"fragment {reference.Text} does not resolve", reference.Location, fullId);
            return;
        }

        var depth = scope.DocumentScope.Depth + 1;
        if (depth > MaxFragmentDepth)
        {
            d.Add(Checks.Fragment, $"fragment {reference.Text} is nested {depth} deep; fragments nest at most {MaxFragmentDepth} deep", reference.Location, fullId);
            return;
        }

        foreach (var (key, value) in bindings)
            CollectExpressions(value, scope, $"use {fullId}, with.{key}", fullId, plan.OtherExpressions);

        var raw = library.Yaml("fragments", reference.Reference.Name);
        var file = library.Relative(library.PathOf("fragments", reference.Reference.Name)!);
        d.AddRange(library.Diagnostics.Where(x => x.Location?.File == file));
        if (raw is null)
            return;

        var substituted = parameters.Substitute(raw, parameters.Bind(raw, reference.Text, bindings, r.Map.Location, fullId), fullId, fullId);

        var read = DocumentReader.Read(substituted, "fragment", reference.Reference.Name, file, reference.Reference, d);
        if (read is null)
            return;

        var fragmentScope = new Scope
        {
            Id = fullId,
            Prefix = fullId + ".",
            Kind = ScopeKind.Fragment,
            Parent = scope,
            Document = read.Info,
            Bindings = bindings,
            UseId = fullId,
            ExitRoutes = routes,
            UseLocation = r.Map.Location,
            Depth = depth,
            BranchRoot = branchRoot,
        };
        read.Info.Defaults = DocumentReader.ReadDefaults(read.Defaults, fragmentScope, d);
        CollectDefaultGuards(read.Info.Defaults);
        CollectDocumentExpressions(read.Info, fragmentScope);
        var instance = new FragmentInstance(fullId, reference, fragmentScope, isProtected, tracker, r.Map.Location);
        plan.Instances.Add(instance);

        var first = lane.Count;
        if (read.Steps is not null)
            Expand(read.Steps, fragmentScope, lane, laneId);
        layout.InstanceSpans[fullId] = (laneId, first, lane.Count - 1);
        if (isProtected)
            foreach (var step in PlanLayout.Walk(lane.Skip(first)))
                step.Protected = true;
    }

    void ExpandForEach(MapReader r, string id, string fullId, Scope scope, List<Step> lane, string laneId)
    {
        var fe = MapReader.Of(r.Node("for_each"), d, "for_each", fullId);
        if (fe is null)
            return;
        var itemsNode = fe.Required("items");
        var mode = fe.Enum("mode", ["parallel", "chain"]) ?? "parallel";
        var maxConcurrency = fe.Int("max_concurrency");
        var stepNode = fe.Required("step");
        fe.Finish();

        var container = StepReader.Read(r, fullId, id, mode == "chain" ? StepForm.Chain : StepForm.Parallel, scope, d);
        r.Finish();

        Expression? items = null;
        IReadOnlyList<YNode>? known = null;
        switch (itemsNode)
        {
            case YSeq literal:
                known = literal.Items;
                break;
            case YMap m when m.IsSingleKeyMap("expr", out var e) && e is YScalar s:
                items = new Expression(s.Text, ExpressionUse.Items, scope, s.Location, "for_each.items", fullId);
                container.Expressions.Add(items);
                known = (StaticValue(s.Text, scope) as YSeq)?.Items;
                break;
            case null:
                break;
            default:
                d.Add(Checks.Schema, "for_each.items must be a list or { expr: <cel> }", itemsNode.Location, fullId);
                break;
        }

        // docs/03 section 8.2: the list is known when the plan is bound (a parameter, or the run's repositories). One
        // known only later, such as a step's output, is plan.expand's; bound without it, the run would take one item.
        if (known is null && items is not null && options.Repositories is not null)
            d.Add(Checks.Expression, $"for_each.items '{items.Text}' is not known when the run starts: use a parameter or run.repositories, or plan.expand for a list made at run time",
                items.Location, fullId);

        container.Container = new Container
        {
            Mode = mode,
            MaxConcurrency = maxConcurrency,
            FromForEach = true,
            Items = items,
            ItemsKnown = known is not null,
        };
        layout.Add(container, lane, laneId);
        if (stepNode is null)
            return;

        // A list known only at run time is shown with one representative branch.
        var count = known?.Count ?? 1;
        for (var i = 0; i < count; i++)
        {
            var branchId = $"{id}_{i}";
            var branchScope = new Scope
            {
                Id = $"{fullId}_{i}",
                Prefix = $"{scope.Prefix}{branchId}.",
                Kind = ScopeKind.Branch,
                Parent = scope,
                Document = scope.Document,
                IsForEach = true,
                Item = known?[i],
                BranchIndex = i,
                ContainerId = fullId,
            };
            var branch = new Branch { Index = i, Scope = branchScope };
            container.Container.Branches.Add(branch);
            var branchLane = $"{fullId}#{i}";
            layout.Lanes[branchLane] = branch.Steps;
            switch (stepNode)
            {
                case YSeq list:
                    Expand(list, branchScope, branch.Steps, branchLane);
                    break;
                case YMap single when single.Has("use"):
                    ExpandBranchUse(single, branchId, branchScope, branch.Steps, branchLane);
                    break;
                case YMap single:
                    ExpandBranchStep(single, branchId, branchScope, branch.Steps, branchLane);
                    break;
                default:
                    d.Add(Checks.Schema, "for_each.step must be a step, a use of a fragment, or a list of steps", stepNode.Location, fullId);
                    break;
            }
        }
    }

    /// <summary>A branch made of one step: its id is the branch id, and it has no routes.</summary>
    void ExpandBranchStep(YMap map, string branchId, Scope branchScope, List<Step> lane, string laneId)
    {
        var flatScope = new Scope
        {
            Id = branchScope.Id,
            Prefix = branchScope.Parent!.Prefix,
            Kind = ScopeKind.Branch,
            Parent = branchScope.Parent,
            Document = branchScope.Document,
            IsForEach = branchScope.IsForEach,
            Item = branchScope.Item,
            BranchIndex = branchScope.BranchIndex,
            ContainerId = branchScope.ContainerId,
        };
        if (map.Has("routes"))
            d.Add(Checks.ParallelRoutes, "a branch has no routes: its outcome's class is reported to the join (docs/03 section 8.1)",
                map["routes"]!.Location, flatScope.Prefix + branchId);
        var stripped = new YMap(map.Entries.Where(e => e.Key.Text != "routes").ToList(), map.Location);
        ExpandEntry(stripped, flatScope, lane, laneId, branchId);
    }

    void ExpandBranchUse(YMap map, string branchId, Scope branchScope, List<Step> lane, string laneId)
    {
        var r = new MapReader(map, d, "a for_each step", branchScope.Parent!.Prefix + branchId);
        r.Refuse("id", "a for_each step takes its id from the for_each; remove this id");
        var flatScope = new Scope
        {
            Id = branchScope.Id,
            Prefix = branchScope.Parent!.Prefix,
            Kind = ScopeKind.Branch,
            Parent = branchScope.Parent,
            Document = branchScope.Document,
            IsForEach = branchScope.IsForEach,
            Item = branchScope.Item,
            BranchIndex = branchScope.BranchIndex,
            ContainerId = branchScope.ContainerId,
        };
        ExpandUse(r, branchId, flatScope.Prefix + branchId, flatScope, lane, laneId, branchRoot: true);
    }

    void ExpandParallel(MapReader r, string id, string fullId, Scope scope, List<Step> lane, string laneId)
    {
        var p = MapReader.Of(r.Node("parallel"), d, "parallel", fullId);
        if (p is null)
            return;
        var branchesNode = p.Node("branches");
        var joinNode = p.Node("join");
        var join = "all";
        if (joinNode is YScalar { IsNull: false } js)
        {
            if (js.Text is "all" or "any" || js.AsLong() is > 0)
                join = js.Text;
            else
                p.Error("join must be all, any or a positive number", js.Location);
        }

        var maxConcurrency = p.Int("max_concurrency");
        p.Finish();
        var container = StepReader.Read(r, fullId, id, StepForm.Parallel, scope, d);
        r.Finish();
        container.Container = new Container { Mode = "parallel", Join = join, MaxConcurrency = maxConcurrency };
        layout.Add(container, lane, laneId);

        var entries = LibraryItemReader.Seq(branchesNode, d, "parallel.branches");
        for (var i = 0; i < entries.Count; i++)
        {
            var branchScope = new Scope
            {
                Id = $"{fullId}#{i}",
                Prefix = scope.Prefix,
                Kind = ScopeKind.Branch,
                Parent = scope,
                Document = scope.Document,
                BranchIndex = i,
                ContainerId = fullId,
            };
            var branch = new Branch { Index = i, Scope = branchScope };
            container.Container.Branches.Add(branch);
            var branchLane = $"{fullId}#{i}";
            layout.Lanes[branchLane] = branch.Steps;
            if (entries[i] is YMap m && m.Has("routes"))
            {
                d.Add(Checks.ParallelRoutes, "a branch has no routes: its outcome's class is reported to the join (docs/03 section 8.1)",
                    m["routes"]!.Location, scope.Prefix + m["id"].ScalarText());
                ExpandEntry(new YMap(m.Entries.Where(e => e.Key.Text != "routes").ToList(), m.Location), branchScope, branch.Steps, branchLane, null);
            }
            else
                ExpandEntry(entries[i], branchScope, branch.Steps, branchLane, null);
        }
    }

    /// <summary>
    /// The value of a <c>for_each</c> items expression when it is known at load: a literal list reached
    /// through parameters (<c>params.angles</c>), or null when it is known only at binding.
    /// </summary>
    YNode? StaticValue(string text, Scope scope)
    {
        if (text.Trim() == "run.repositories" && options.Repositories is { } repositories)
        {
            var at = new SourceLocation("(run)", 1, 1);
            return new YSeq(repositories.Select(r => (YNode)new YScalar(r, false, at)).ToList(), at);
        }

        var match = ParamPath().Match(text.Trim());
        if (!match.Success)
            return null;
        var name = match.Groups[1].Value;
        var docScope = scope.DocumentScope;
        var decl = docScope.Document.Parameter(name);
        if (docScope.Kind == ScopeKind.Fragment && docScope.Bindings.TryGetValue(name, out var bound))
            return Literal(bound, docScope.Parent!);
        if (docScope.Kind == ScopeKind.Template && options.Parameters?.TryGetValue(name, out var given) == true)
            return given;
        return decl?.Default is { } dflt ? Literal(dflt, docScope) : null;
    }

    YNode? Literal(YNode node, Scope scope) =>
        node.IsSingleKeyMap("expr", out var e) ? e is YScalar s ? StaticValue(s.Text, scope) : null
        : node is YUnbound ? null
        : node;

    // ---- Expressions outside steps -------------------------------------------------------------

    public void CollectDefaultGuards(Defaults defaults)
    {
        foreach (var route in defaults.ByClass.Values.Concat(defaults.ByOutcome.Values))
            plan.OtherExpressions.AddRange(StepReader.Guards(route.Target));
    }

    public void CollectDocumentExpressions(DocumentInfo info, Scope scope)
    {
        foreach (var p in info.Parameters)
            if (p.Default is { } dflt)
                CollectExpressions(dflt, scope, $"parameter {p.Name} default", null, plan.OtherExpressions);
        if (info.BranchPattern is { } pattern)
            foreach (var e in Expressions.TemplateText.Expressions(pattern))
                plan.OtherExpressions.Add(new Expression(e.Text, ExpressionUse.Text, scope, info.BranchPatternLocation!, "metadata.branch_pattern"));
    }

    static void CollectExpressions(YNode node, Scope scope, string where, string? stepId, List<Expression> into)
    {
        switch (node)
        {
            case YMap m when m.IsSingleKeyMap("expr", out var e):
                if (e is YScalar s)
                    into.Add(new Expression(s.Text, ExpressionUse.Value, scope, s.Location, where, stepId));
                break;
            case YMap m:
                foreach (var (key, value) in m.Entries)
                    CollectExpressions(value, scope, $"{where}.{key.Text}", stepId, into);
                break;
            case YSeq q:
                foreach (var item in q.Items)
                    CollectExpressions(item, scope, where, stepId, into);
                break;
        }
    }
}
