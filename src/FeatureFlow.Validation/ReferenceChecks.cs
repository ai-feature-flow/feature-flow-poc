using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Validation;

/// <summary>Every library reference the plan writes resolves (check 19), to an item of the type its field takes (check 1).</summary>
sealed class ReferenceChecks(Plan plan, LibrarySet libraries, DiagnosticBag d)
{
    // ---- References (check 19) and their types (check 1) ---------------------------------------

    public void CheckReferences()
    {
        foreach (var type in plan.Document.ArtifactTypes)
            Resolve(type, "artifact_types", null);
        if (plan.Document.MultiRepositoryTemplate is { } several)
            Resolve(several, "templates", null);
        foreach (var instance in plan.Instances)
            foreach (var type in instance.Scope.Document.ArtifactTypes)
                Resolve(type, "artifact_types", instance.Id);

        foreach (var step in plan.AllSteps)
        {
            if (step.Agent is { } agent)
            {
                Resolve(agent.Role, "roles", step.Id);
                Resolve(agent.Task, "tasks", step.Id);
                foreach (var skill in agent.Skills)
                    Resolve(skill, "skills", step.Id);
                foreach (var template in agent.Planning?.Templates ?? [])
                    Resolve(template, "templates", step.Id);
            }

            if (step.Decision is { } decision)
            {
                Resolve(decision.Prompt, "prompts", step.Id);
                foreach (var file in decision.Session?.Files ?? [])
                    Resolve(file.Type, "artifact_types", step.Id);
            }

            foreach (var produced in step.Produces)
                Resolve(produced.Type, "artifact_types", step.Id);
            foreach (var consumed in step.Consumes)
                Resolve(consumed.Type, "artifact_types", step.Id);
            foreach (var route in step.Routes)
                foreach (var escalate in Escalations(route.Target))
                    Resolve(escalate.Prompt, "prompts", step.Id);
            foreach (var input in ReferenceInputs(step))
                Resolve(input.Ref, input.Type, step.Id);
        }

        foreach (var instance in plan.Instances)
            foreach (var route in instance.Scope.ExitRoutes)
                foreach (var escalate in Escalations(route.Target))
                    Resolve(escalate.Prompt, "prompts", instance.Id);
    }

    public static IEnumerable<Escalate> Escalations(RouteTarget target) => target switch
    {
        Escalate e => [e],
        Guarded g => g.Entries.SelectMany(e => Escalations(e.Target)),
        _ => [],
    };

    /// <summary>
    /// Action inputs that hold library references (<see cref="ActionInput.References"/>), with the item type each names; for
    /// <c>plan.expand</c>, also those of the step it creates per item, by that step's own action.
    /// </summary>
    public static IEnumerable<(ItemRef Ref, string Type)> ReferenceInputs(Step step) =>
        step.Descriptor is { } descriptor ? ReferenceInputs(descriptor, step.With) : [];

    public static IEnumerable<(ItemRef Ref, string Type)> ReferenceInputs(ActionDescriptor descriptor, YMap? with)
    {
        if (with is null)
            yield break;
        foreach (var input in descriptor.Inputs.Where(i => i.References is not null))
            if (Literal(with[input.Name]) is { } reference)
                yield return (reference, input.References!);
        if (descriptor.Handling == ActionHandling.Expand && ExpandedStep(with) is { } inner)
            foreach (var reference in ReferenceInputs(inner.Descriptor, inner.With))
                yield return reference;
    }

    /// <summary><c>plan.expand</c>'s step, with its action's descriptor, when the step names a known action.</summary>
    public static (ActionDescriptor Descriptor, YMap? With)? ExpandedStep(YMap with) =>
        with["step"] is YMap inner && Actions.Get(inner["action"].ScalarText()) is { } descriptor ? (descriptor, inner["with"] as YMap) : null;

    public static ItemRef? Literal(YNode? node) => node switch
    {
        YScalar { IsNull: false } s => new ItemRef(s.Text, LibraryReference.TryParse(s.Text), s.Location),
        YUnbound u => new ItemRef(u.Parameter, null, u.Location, Unbound: true),
        _ => null,
    };

    void Resolve(ItemRef? reference, string type, string? stepId)
    {
        if (reference is null || reference.Unbound)
            return;
        if (reference.Reference is not { } r)
        {
            d.Add(Checks.Schema, LibraryReference.ConstraintRefusal(reference.Text)
                ?? $"'{reference.Text}' is not a library reference (<library>:<type>/<name>)",
                reference.Location, stepId);
            return;
        }

        if (r.Type != type)
        {
            d.Add(Checks.Schema, $"{reference.Text} names {r.Type}, but this field takes {type}", reference.Location, stepId);
            return;
        }

        if (libraries.Resolve(r) is null)
            d.Add(Checks.ReferenceResolves, $"{reference.Text} does not resolve", reference.Location, stepId);
    }
}
