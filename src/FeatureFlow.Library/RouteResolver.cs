using FeatureFlow.Model;
using FeatureFlow.Model.Plans;

namespace FeatureFlow.Library;

/// <summary>Resolves every outcome's route after defaults (docs/03 section 4.3).</summary>
sealed class RouteResolver(DiagnosticBag d, Plan plan, PlanLayout layout)
{
    public void ResolveRoutes()
    {
        foreach (var step in plan.AllSteps)
        {
            var unknown = (step.Form == StepForm.Action && step.Descriptor is null)
                          || (step.Form is StepForm.Agent or StepForm.Decision && step.DeclaredOutcomes.Count == 0);
            if (unknown)
            {
                // Checks 2 and 6 report the step; its routes as written still count, so nothing else cascades.
                foreach (var route in step.Routes)
                    if (Target(route.Target, route.Scope, step) is { } t)
                        step.ResolvedRoutes.Add(new ResolvedRoute(route.Outcome, OutcomeClass.None, t, RouteSource.Step));
                continue;
            }
            foreach (var outcome in step.Outcomes())
                if (Resolve(step, outcome) is { } resolved)
                    step.ResolvedRoutes.Add(resolved);
        }
    }

    ResolvedRoute? Resolve(Step step, Outcome outcome)
    {
        var own = step.Routes.FirstOrDefault(r => r.Outcome == outcome.Name);
        if (own is not null)
            return Target(own.Target, own.Scope, step) is { } t ? new ResolvedRoute(outcome.Name, outcome.Class, t, RouteSource.Step) : null;

        if (Fallback(step.Scope, outcome, step.Lane, step.LaneIndex + 1) is { } fallback)
            return fallback;

        d.Add(Checks.OutcomeRouted,
            $"outcome '{outcome.Name}' (class {outcome.Class.Name()}) has no route after defaults are applied",
            step.RoutesLocation ?? step.OutcomesLocation ?? step.Location, step.Id);
        return null;
    }

    /// <summary>
    /// The route of an outcome with no route of its own, written in <paramref name="scope"/> at a position
    /// whose next step in the lane is <paramref name="nextIndex"/> (docs/03 section 4.3). In a branch the
    /// outcome is reported to the join and no document defaults apply (section 8.1). Otherwise the
    /// document's own <c>defaults</c> apply, by outcome name then by class; a fragment's steps do not fall
    /// through to their caller's defaults (LOG 72), so a fragment routes its own failures, normally to its
    /// exits. Then: for class success, the next step in list order within the same document; for
    /// <c>attempts_exhausted</c>, the engine's escalation. Returns null when none applies.
    /// </summary>
    ResolvedRoute? Fallback(Scope scope, Outcome outcome, string laneId, int nextIndex)
    {
        var inBranch = scope.Kind == ScopeKind.Branch;
        if (!inBranch)
        {
            var defaults = scope.DocumentScope.Document.Defaults;
            if (defaults.ByOutcome.TryGetValue(outcome.Name, out var byOutcome))
                return Target(byOutcome.Target, scope.DocumentScope, null) is { } t ? new ResolvedRoute(outcome.Name, outcome.Class, t, RouteSource.ByOutcome) : null;
            if (outcome.Class != OutcomeClass.None && defaults.ByClass.TryGetValue(outcome.Class, out var byClass))
                return Target(byClass.Target, scope.DocumentScope, null) is { } t ? new ResolvedRoute(outcome.Name, outcome.Class, t, RouteSource.ByClass) : null;
        }

        if (outcome.Class == OutcomeClass.Success && Next(scope, laneId, nextIndex) is { } next)
            return new ResolvedRoute(outcome.Name, outcome.Class, next, RouteSource.Next);
        if (outcome.Name == Actions.AttemptsExhausted)
            return new ResolvedRoute(outcome.Name, outcome.Class, new ResolvedEscalate(null, null), RouteSource.EngineDefault);
        if (inBranch)
            return new ResolvedRoute(outcome.Name, outcome.Class, new ResolvedBranchEnd(laneId[..laneId.LastIndexOf('#')]), RouteSource.Next);
        return null;
    }

    /// <summary>
    /// The next step in list order, without leaving the document the position belongs to. Past a branch's
    /// last step is its join; past a template's last step the run ends; past a fragment's last step there is
    /// nothing, because a fragment is left only by an exit.
    /// </summary>
    Resolved? Next(Scope scope, string laneId, int index)
    {
        var lane = layout.Lanes[laneId];
        var doc = scope.DocumentScope;
        var limit = scope.Kind != ScopeKind.Branch && doc.Kind == ScopeKind.Fragment && !doc.Standalone
            ? layout.InstanceSpans[doc.UseId!].Last + 1
            : lane.Count;
        if (index < limit)
            return new ResolvedStep(lane[index].Id, false);
        if (scope.Kind == ScopeKind.Branch)
            return new ResolvedBranchEnd(laneId[..laneId.LastIndexOf('#')]);
        return doc.Kind == ScopeKind.Template ? new ResolvedEnd("completed") : null;
    }

    Resolved? Target(RouteTarget target, Scope scope, Step? from)
    {
        switch (target)
        {
            case ToStep to:
                if (layout.FindStep(to.Id, scope) is { } id)
                    return new ResolvedStep(id, to.CleanUp);
                d.Add(Checks.RouteTarget, $"route target '{to.Id}' is not a step{(scope.Prefix.Length > 0 ? $" in {scope.Id}" : "")}", to.Location, from?.Id);
                return null;
            case EndRun end:
                return new ResolvedEnd(end.Status);
            case Escalate escalate:
                return new ResolvedEscalate(escalate.DecisionType, escalate.Prompt);
            case ExitFragment exit:
                return Exit(exit, scope, from);
            case Guarded guarded:
                var entries = new List<(Expression?, Resolved)>();
                foreach (var entry in guarded.Entries)
                    if (Target(entry.Target, scope, from) is { } t)
                        entries.Add((entry.When, t));
                return entries.Count == guarded.Entries.Count ? new ResolvedGuarded(entries) : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// An exit routes like an outcome of the <c>use</c> entry, in the caller: the entry's route, then
    /// <see cref="Fallback"/> at the position after the fragment (docs/03 section 11).
    /// </summary>
    Resolved? Exit(ExitFragment exit, Scope scope, Step? from)
    {
        var fragment = scope.DocumentScope;
        if (fragment.Kind != ScopeKind.Fragment)
        {
            d.Add(Checks.RouteTarget, $"exit '{exit.Exit}' is used outside a fragment", exit.Location, from?.Id);
            return null;
        }

        var declared = fragment.Document.Exits.FirstOrDefault(e => e.Name == exit.Exit);
        if (declared is null)
        {
            d.Add(Checks.RouteTarget, $"exit '{exit.Exit}' is not one of the fragment's exits ({string.Join(", ", fragment.Document.Exits.Select(e => e.Name))})", exit.Location, from?.Id);
            return null;
        }

        if (fragment.Standalone)
            return new ResolvedExit(exit.Exit);
        if (fragment.BranchRoot)
            return new ResolvedBranchEnd(fragment.Parent!.ContainerId!, declared.Class);

        var route = fragment.ExitRoutes.FirstOrDefault(r => r.Outcome == exit.Exit);
        if (route is not null)
            return Target(route.Target, fragment.Parent!, null);
        var span = layout.InstanceSpans[fragment.UseId!];
        if (Fallback(fragment.Parent!, declared, span.Lane, span.Last + 1) is { } fallback)
            return fallback.Target;

        d.Add(Checks.Fragment, $"exit '{exit.Exit}' (class {declared.Class.Name()}) of fragment use '{fragment.UseId}' is not routed", fragment.UseLocation, fragment.UseId);
        return null;
    }
}
