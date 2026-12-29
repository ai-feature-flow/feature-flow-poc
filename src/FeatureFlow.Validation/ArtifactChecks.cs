using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Validation;

/// <summary>The artifacts steps produce and consume (checks 11 and 12), and those a failure route needs (37).</summary>
sealed class ArtifactChecks(Plan plan, LibrarySet libraries, DiagnosticBag d)
{
    // ---- Artifacts: producers and evidence types (checks 11 and 12) ----------------------------

    public void CheckArtifacts()
    {
        var allowed = AllowedTypes();
        var producers = plan.AllSteps.SelectMany(s => s.Produces.Select(p => (Step: s, Out: p))).ToList();

        foreach (var (step, produced) in producers)
        {
            // An artifact consumed from another run or execution is staged as parent/<name>, root/<name>, previous/<name> or
            // child/<id>/<name>.
            if (produced.Name is "parent" or "root" or "child" or "previous")
                d.Add(Checks.ArtifactProducer,
                    $"may not produce an artifact named '{produced.Name}': a step's inputs use that name for artifacts from other runs or executions " +
                    $"({produced.Name}/...)",
                    produced.Location, step.Id);
            if (produced.Type is not { Reference: { } typeRef } type)
                continue;
            if (!allowed.TryGetValue(step.Scope.DocumentScope.Id, out var set) || !set.Contains(Key(typeRef)))
                d.Add(Checks.ArtifactProducer,
                    $"produces '{produced.Name}' as {type.Text}, which neither {step.Scope.DocumentScope.Document.Name} nor a fragment it uses lists in " +
                    "artifact_types",
                    produced.Location, step.Id);
            if (step.Form is StepForm.Agent or StepForm.Decision && ArtifactType(typeRef)?.Evidence == true)
                d.Add(Checks.EvidenceType,
                    $"{(step.Form == StepForm.Agent ? "an agent step" : "a decision")} may not produce '{produced.Name}' of evidence type {type.Text}; only " +
                    "engine actions produce evidence",
                    produced.Location, step.Id);
            // An import registers files someone else wrote: it may not forge evidence.
            if (step.Action == "artifact.import" && ArtifactType(typeRef)?.Evidence == true)
                d.Add(Checks.EvidenceType,
                    $"artifact.import may not produce '{produced.Name}' of evidence type {type.Text}; an imported file is not evidence the engine made",
                    produced.Location, step.Id);
        }

        foreach (var step in plan.AllSteps.Where(s => s.Action == "artifact.import"))
            foreach (var file in (step.With?["files"] as YSeq)?.Items.OfType<YMap>() ?? [])
                if (ReferenceChecks.Literal(file["type"]) is { Reference: { } r } fileType && ArtifactType(r)?.Evidence == true)
                    d.Add(Checks.EvidenceType,
                        $"artifact.import may not import '{file["name"].ScalarText()}' as evidence type {fileType.Text}; an imported file is not evidence " +
                        "the engine made",
                        fileType.Location, step.Id);

        foreach (var step in plan.AllSteps)
            foreach (var file in step.Decision?.Session?.Files ?? [])
                if (file.Type?.Reference is { } r && ArtifactType(r)?.Evidence == true)
                    d.Add(Checks.EvidenceType,
                        $"a session may not produce '{file.Name}' of evidence type {file.Type.Text}; only engine actions produce evidence",
                        step.Decision!.Session!.Location, step.Id);

        // Producers of one name that are visible to each other must agree on its type.
        foreach (var group in producers.Where(p => p.Out.Type?.Reference is not null).GroupBy(p => (Branch(p.Step), p.Out.Name)))
        {
            var types = group.Select(p => p.Out.Type!.Reference!).DistinctBy(Key).ToList();
            for (var i = 1; i < types.Count; i++)
                if (!Compatible(types[i], types[0]) && !Compatible(types[0], types[i]))
                {
                    var (step, produced) = group.First(p => Key(p.Out.Type!.Reference!) == Key(types[i]));
                    d.Add(Checks.ArtifactProducer,
                        $"produces '{produced.Name}' as {types[i]}, but another step produces it as {types[0]}, and neither type is compatible with the other",
                        produced.Location, step.Id);
                }
        }

        if (plan.Root.Standalone)
            return;

        foreach (var step in plan.AllSteps)
        {
            var consumed = step.Consumes.Select(c => c.Name).ToHashSet();
            foreach (var input in step.Consumes)
            {
                if (input.From.StartsWith("child:", StringComparison.Ordinal))
                {
                    if (plan.FindStep(input.From["child:".Length..], step.Scope) is null)
                        d.Add(Checks.ArtifactProducer, $"consumes '{input.Name}' from child '{input.From[6..]}', which is not a step", input.Location, step.Id);
                    continue;
                }

                // A previous execution's artifact was produced in this run, so its producer is checked as a current one's.
                if (input.From is not ("current" or "previous") || input.Optional || input.Name == PlanValidator.FindingsLedger)
                    continue;
                var visible = producers.Where(p => p.Out.Name == input.Name && Visible(p.Step, step)).ToList();
                if (visible.Count == 0)
                {
                    d.Add(Checks.ArtifactProducer, $"consumes '{input.Name}', which no step produces; mark it optional or produce it", input.Location, step.Id);
                    continue;
                }

                if (input.Type?.Reference is { } wanted)
                    foreach (var (producer, produced) in visible)
                        if (produced.Type?.Reference is { } given && !Compatible(given, wanted))
                            d.Add(Checks.ArtifactProducer,
                                $"consumes '{input.Name}' as {wanted}, but step {producer.Id} produces {given}, which is not compatible",
                                input.Location, step.Id);
            }

            foreach (var name in step.Ratifies.Values.SelectMany(v => v).Distinct())
                if (!consumed.Contains(name))
                    d.Add(Checks.ArtifactProducer, $"ratifies '{name}', which the step does not consume", step.Location, step.Id);
        }
    }

    /// <summary>Artifact types a step may use: its document's, and those of every fragment the document uses, transitively.</summary>
    Dictionary<string, HashSet<string>> AllowedTypes()
    {
        var scopes = plan.Instances.Select(i => i.Scope).Append(plan.Root).ToList();
        var result = new Dictionary<string, HashSet<string>>();
        HashSet<string> For(Scope s)
        {
            if (result.TryGetValue(s.Id, out var set))
                return set;
            set = s.Document.ArtifactTypes.Where(t => t.Reference is not null).Select(t => Key(t.Reference!)).ToHashSet();
            result[s.Id] = set;
            foreach (var child in scopes.Where(c => c.Parent?.DocumentScope == s))
                set.UnionWith(For(child));
            return set;
        }

        foreach (var s in scopes)
            For(s);
        return result;
    }

    static string Key(LibraryReference r) => $"{r.Library}:{r.Type}/{r.Name}";

    ArtifactTypeItem? ArtifactType(LibraryReference r) =>
        r.Type == "artifact_types" ? libraries.Resolve(r)?.ArtifactType(r.Name) : null;

    /// <summary>The same type, or <paramref name="given"/> declares <c>compatible_with</c> <paramref name="wanted"/>.</summary>
    bool Compatible(LibraryReference given, LibraryReference wanted) =>
        Key(given) == Key(wanted)
        || (ArtifactType(given)?.CompatibleWith.Any(c => c.Reference is { } cr && Key(cr) == Key(wanted)) ?? false);

    /// <summary>The innermost <c>for_each</c> branch a step is in, or "" (names produced in a branch are scoped to it).</summary>
    static string Branch(Step step) => Branches(step).FirstOrDefault() ?? "";

    static IEnumerable<string> Branches(Step step)
    {
        for (var s = step.Scope; s is not null; s = s.Parent)
            if (s.Kind == ScopeKind.Branch && s.IsForEach)
                yield return s.Id;
    }

    static bool Visible(Step producer, Step consumer)
    {
        var branch = Branch(producer);
        return branch.Length == 0 || Branches(consumer).Contains(branch);
    }

    // ---- Artifacts a failure route needs (check 37) --------------------------------------------

    /// <summary>
    /// A route on a failure outcome, from step A to step B, where B consumes (optionally or not) an artifact A declares but
    /// not for that outcome: B starts without A's evidence of why it was sent there, or with an earlier execution's. A
    /// list-form <c>produces</c> keeps its artifacts for success outcomes only. A <c>blocked</c> outcome is not checked: it
    /// produces a reason, not evidence, and the reason reaches the step it routes to.
    /// </summary>
    public void CheckFailureRoutes()
    {
        foreach (var from in plan.AllSteps)
        {
            var declared = from.Produces.GroupBy(p => p.Name).ToDictionary(g => g.Key, g => g.ToList());
            if (declared.Count == 0)
                continue;
            foreach (var route in from.ResolvedRoutes)
            {
                if (from.Outcomes().FirstOrDefault(o => o.Name == route.Outcome) is not { } outcome || outcome.Class != OutcomeClass.Failure)
                    continue;
                foreach (var stepId in Targets(route.Target).Distinct())
                {
                    if (plan.FindStep(stepId, from.Scope) is not { } to)
                        continue;
                    foreach (var input in to.Consumes.Where(c => c.From == "current" && declared.ContainsKey(c.Name)).DistinctBy(c => c.Name))
                    {
                        var kept = declared[input.Name];
                        if (kept.Any(p => p.Outcome == outcome.Name))
                            continue;
                        var on = kept.SelectMany(p => p.Outcome is { } named ? [named] : from.Outcomes().Where(o => o.Class == OutcomeClass.Success)
                            .Select(o => o.Name))
                            .Distinct().Order(StringComparer.Ordinal);
                        d.Add(Checks.FailureRouteArtifact,
                            $"routes '{outcome.Name}' to {to.Id}, which consumes '{input.Name}', but this step keeps '{input.Name}' only for " +
                            $"{string.Join(", ", on)}; " +
                            $"declare it for '{outcome.Name}' too (produces: {{ <outcome>: [...] }})",
                            kept[0].Location, from.Id);
                    }
                }
            }
        }
    }

    /// <summary>The steps a resolved route can enter: its step, or any of a guarded route's.</summary>
    static IEnumerable<string> Targets(Resolved target) => target switch
    {
        ResolvedStep s => [s.StepId],
        ResolvedGuarded g => g.Entries.SelectMany(e => Targets(e.Target)),
        _ => [],
    };
}
