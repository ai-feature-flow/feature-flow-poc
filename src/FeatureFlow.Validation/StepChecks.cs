using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Validation;

/// <summary>
/// What each step declares: its action, inputs and outcomes (checks 1, 2, 6 and 31), write access (13), decision types
/// (16) and tracker statuses (1).
/// </summary>
sealed class StepChecks(Plan plan, LibrarySet libraries, DiagnosticBag d)
{
    // ---- Action inputs the plan writes (check 31) ----------------------------------------------

    /// <summary>
    /// Check 31 at load: every <c>with</c> key is an input of the action, and a literal has its input's kind and allowed
    /// value. Expressions, artifacts and unbound parameters are left to step start, as is the action's rule across inputs.
    /// Inside <c>plan.expand</c>'s step (<paramref name="items"/>) a <c>$.</c> path is the item's value, checked when the
    /// patch that adds the step is validated.
    /// </summary>
    void CheckInputs(ActionDescriptor descriptor, YMap? with, Step step, bool items)
    {
        if (with is null)
            return;
        foreach (var (key, value) in with.Entries)
        {
            if (descriptor.Inputs.FirstOrDefault(i => i.Name == key.Text) is { Literal: true } && Plain(value, items) is null)
                d.Add(Checks.StepInputs, value is YScalar { IsNull: true }
                    ? $"{descriptor.Name} input '{key.Text}' must be written as a literal value, not null; leave it out for its default"
                    : $"{descriptor.Name} input '{key.Text}' must be written as a literal, not {ReadableForm.Describe(value, step.Scope)}", key.Location,
                        step.Id);
            foreach (var error in descriptor.InputErrors(new Dictionary<string, object?> { [key.Text] = Plain(value, items) }, rule: false))
                d.Add(Checks.StepInputs, error, key.Location, step.Id);
        }
        if (descriptor.Handling == ActionHandling.Expand && ReferenceChecks.ExpandedStep(with) is { } inner)
            CheckInputs(inner.Descriptor, inner.With, step, items: true);
    }

    /// <summary>A literal's plain value; null for what is known only at step start.</summary>
    static object? Plain(YNode node, bool items) => node switch
    {
        YUnbound => null,
        YMap m when m.IsSingleKeyMap("expr", out _) => null,
        YScalar { IsNull: false } s when items && s.Text.StartsWith("$.", StringComparison.Ordinal) => null,
        _ => node.ToPlain(),
    };

    // ---- Actions (check 2), outcomes (6) and outcome names (1) --------------------------------

    public void CheckActionsAndOutcomes()
    {
        foreach (var step in plan.AllSteps)
        {
            if (step.Form == StepForm.Action && step.Action is { } action)
            {
                if (step.Descriptor is not { } descriptor)
                {
                    d.Add(Checks.UnknownAction, $"unknown action '{action}'", step.Location, step.Id);
                    continue;
                }

                CheckInputs(descriptor, step.With, step, items: false);
            }

            if (step.Form is StepForm.Agent or StepForm.Decision)
            {
                if (step.DeclaredOutcomes.Count == 0)
                {
                    d.Add(Checks.Outcomes, $"{(step.Form == StepForm.Agent ? "an agent step" : "a decision")} declares at least one outcome",
                        step.OutcomesLocation ?? step.Location, step.Id);
                    continue;
                }

                if (step.DeclaredOutcomes.Any(o => o.Name == Actions.AttemptsExhausted))
                {
                    d.Add(Checks.Outcomes, $"'{Actions.AttemptsExhausted}' is added by the engine and may not be declared",
                        step.OutcomesLocation ?? step.Location, step.Id);
                    continue;
                }
            }

            var names = step.Outcomes().Select(o => o.Name).ToHashSet();
            void Known(string name, string what, SourceLocation location)
            {
                if (!names.Contains(name))
                    d.Add(Checks.Schema, $"{what} names '{name}', which is not an outcome of this step ({string.Join(", ", names.Order())})", location,
                        step.Id);
            }

            foreach (var route in step.Routes)
                Known(route.Outcome, "a route", route.Location);
            foreach (var produced in step.Produces.Where(p => p.Outcome is not null))
                Known(produced.Outcome!, "produces", produced.Location);
            foreach (var outcome in step.Ratifies.Keys)
                Known(outcome, "ratifies", step.Location);
            if (step.Ratifies.Count > 1)
                d.Add(Checks.Schema, "ratifies names one outcome: the one that approves the plan", step.Location, step.Id);
            if (step.Ratifies.Count > 0 && step.Decision?.Auto is not null)
                d.Add(Checks.Schema, "a decision that ratifies is a plan approval, which policy.planning.levels resolves; remove decision.auto",
                    step.Decision.TypeLocation, step.Id);
            if (step.Decision?.Auto is { } auto)
                Known(auto, "decision.auto", step.Decision.TypeLocation);
            foreach (var outcome in step.Tracker?.On.Keys ?? [])
                Known(outcome, "tracker.on", step.Tracker!.Location);
        }

        foreach (var instance in plan.Instances)
        {
            var exits = instance.Scope.Document.Exits.Select(e => e.Name).ToHashSet();
            foreach (var route in instance.Scope.ExitRoutes.Where(r => !exits.Contains(r.Outcome)))
                d.Add(Checks.Fragment, $"routes '{route.Outcome}', which is not an exit of {instance.Fragment.Text} ({string.Join(", ", exits.Order())})",
                    route.Location, instance.Id);
            foreach (var outcome in instance.Tracker?.On.Keys.Where(k => !exits.Contains(k)) ?? [])
                d.Add(Checks.Fragment, $"tracker.on names '{outcome}', which is not an exit of {instance.Fragment.Text}", instance.Tracker!.Location,
                    instance.Id);
        }
    }

    // ---- Write access and tools (check 13) -----------------------------------------------------

    public void CheckWriteAccess()
    {
        foreach (var step in plan.AllSteps)
        {
            if (step.Agent is not { } agent)
                continue;
            if (agent.ToolsLocation is { } tools)
                d.Add(Checks.WriteAccess, "a step may not set tools or toolsets; they come from the role", tools, step.Id);
            if (agent.Role?.Reference is not { } roleRef || roleRef.Type != "roles" || libraries.Resolve(roleRef)?.Role(roleRef.Name) is not { } role)
                continue;
            step.EffectiveWriteAccess = agent.WriteAccess ?? role.WriteAccess;
            if (agent.WriteAccess is not { } access)
                continue;
            if (WriteAccess.Rank(access) > WriteAccess.Rank(role.WriteAccess))
                d.Add(Checks.WriteAccess,
                    $"write_access '{access}' exceeds role {roleRef}'s '{role.WriteAccess}'; a step may only tighten its role's access",
                    step.Location, step.Id);
        }
    }

    // ---- Decision types (check 16) -------------------------------------------------------------

    public void CheckDecisionTypes()
    {
        var declared = libraries.DecisionTypes.ToList();
        void Check(string type, SourceLocation location, string? stepId, string what)
        {
            if (!declared.Any(t => t.Matches(type)))
                d.Add(Checks.DecisionType, $"{what} '{type}' is not declared by any library in the run", location, stepId);
        }

        foreach (var step in plan.AllSteps)
        {
            if (step.Decision is { Type: { } type } decision)
                Check(type, decision.TypeLocation, step.Id, "decision type");
            foreach (var route in step.Routes)
                foreach (var escalate in ReferenceChecks.Escalations(route.Target).Where(e => e.DecisionType is not null))
                    Check(escalate.DecisionType!, escalate.Location, step.Id, "escalation type");
        }

        if (plan.Root.Standalone || plan.Document.Level is not { } level)
            return;
        var raised = new List<(string Suffix, string Why)>();
        if (plan.AllSteps.Any(s => s.ResolvedRoutes.Any(r => Raises(r.Target))))
            raised.Add(("escalation", "an escalate route"));
        if (plan.AllSteps.Any(s => s.Limits?.QuestionsMax is not null || s.Limits?.QuestionsTimeout is not null))
            raised.Add(("question", "an agent step with limits.questions"));
        foreach (var step in plan.AllSteps.Where(s => s.Descriptor?.RaisesGate is not null).DistinctBy(s => s.Descriptor!.RaisesGate))
            raised.Add((step.Descriptor!.RaisesGate!, $"an {step.Action} step"));
        if (plan.AllSteps.Any(s => s.Agent?.Planning is not null))
            raised.Add(("patch_approval", "an agent step with planning"));
        foreach (var (suffix, why) in raised)
            Check($"{level}.{suffix}", plan.Document.ExitsLocation ?? plan.Steps[0].Location, null, $"engine-raised type for {why}");
    }

    static bool Raises(Resolved target) => target switch
    {
        ResolvedEscalate e => e.DecisionType is null,
        ResolvedGuarded g => g.Entries.Any(x => Raises(x.Target)),
        _ => false,
    };

    // ---- Tracker statuses (check 1) ------------------------------------------------------------

    public void CheckTracker()
    {
        var statuses = libraries.Statuses.Select(s => s.Name).ToHashSet();
        var trackers = plan.AllSteps.Where(s => s.Tracker is not null).Select(s => (s.Tracker!, s.Id))
            .Concat(plan.Instances.Where(i => i.Tracker is not null).Select(i => (i.Tracker!, i.Id)));
        foreach (var (tracker, id) in trackers)
            foreach (var status in tracker.On.Values.Prepend(tracker.OnStart).OfType<string>())
                if (!statuses.Contains(status))
                    d.Add(Checks.Schema, $"tracker status '{status}' is not in the library's status map ({string.Join(", ", statuses.Order())})",
                        tracker.Location, id);
    }
}
