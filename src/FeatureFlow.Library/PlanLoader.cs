using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Library;

/// <summary>
/// Values known when a template is loaded or bound: parameters, the run's repositories (so a <c>for_each</c>
/// over <c>run.repositories</c> expands in full, docs/03 section 8.2), and the patches applied so far, in order.
/// Plan revision n is the template loaded with the first n - 1 patches (docs/01 section 2).
/// </summary>
public sealed record LoadOptions(
    IReadOnlyDictionary<string, YNode>? Parameters = null,
    IReadOnlyList<string>? Repositories = null,
    IReadOnlyList<PatchDocument>? Patches = null);

/// <summary>
/// Loads a template into an expanded <see cref="Plan"/>: fragments replaced by their steps with ids
/// prefixed (docs/03 section 11; LOG 62), <c>for_each</c> expanded into a <c>parallel</c> or a chain
/// (section 8.2), and every outcome's route resolved after defaults (section 4.3).
/// </summary>
public sealed class PlanLoader
{
    readonly LibrarySet libraries;
    readonly DiagnosticBag d;
    readonly LoadOptions options;

    PlanLoader(LibrarySet libraries, DiagnosticBag diagnostics, LoadOptions options)
    {
        this.libraries = libraries;
        d = diagnostics;
        this.options = options;
    }

    public static Plan? LoadTemplate(LibrarySet libraries, LibraryReference reference, DiagnosticBag diagnostics, LoadOptions? options = null) =>
        new PlanLoader(libraries, diagnostics, options ?? new LoadOptions()).Load(reference, "template");

    /// <summary>
    /// Loads a fragment on its own, with no caller: literal parameter defaults are substituted, other
    /// <c>{ param: }</c> fields stay unbound, and exits are left unrouted.
    /// </summary>
    public static Plan? LoadFragment(LibrarySet libraries, LibraryReference reference, DiagnosticBag diagnostics) =>
        new PlanLoader(libraries, diagnostics, new LoadOptions()).Load(reference, "fragment");

    Plan? Load(LibraryReference reference, string kind)
    {
        var library = libraries.Resolve(reference);
        if (library is null)
        {
            d.Add(Checks.ReferenceResolves, $"{reference} does not resolve");
            return null;
        }

        var raw = library.Yaml(reference.Type, reference.Name);
        d.AddRange(library.Diagnostics.Where(x => x.Location?.File == library.Relative(library.PathOf(reference.Type, reference.Name)!)));
        if (raw is null)
            return null;

        var file = library.Relative(library.PathOf(reference.Type, reference.Name)!);
        var parameters = new FragmentParameters(d);
        var root = kind == "fragment" ? parameters.SubstituteDefaults(raw) : raw;
        var read = DocumentReader.Read(root, kind, reference.Name, file, reference, d);
        if (read is null)
            return null;

        var scope = new Scope
        {
            Id = "",
            Prefix = "",
            Kind = kind == "template" ? ScopeKind.Template : ScopeKind.Fragment,
            Document = read.Info,
            Depth = kind == "template" ? 0 : 1,
            Standalone = kind == "fragment",
        };
        read.Info.Defaults = DocumentReader.ReadDefaults(read.Defaults, scope, d);
        var plan = new Plan { Document = read.Info, Root = scope };
        var layout = new PlanLayout();
        var expander = new StepExpander(libraries, d, options, plan, layout, parameters);
        expander.CollectDefaultGuards(read.Info.Defaults);
        expander.CollectDocumentExpressions(read.Info, scope);

        layout.Lanes[""] = plan.Steps;
        if (read.Steps is not null)
            expander.Expand(read.Steps, scope, plan.Steps, "");
        if (plan.Steps.Count == 0)
            d.Add(Checks.Schema, "the document has no steps", read.Steps?.Location ?? new SourceLocation(file, 1, 1));

        var patcher = new PlanPatcher(d, plan, layout, expander);
        patcher.Apply(options.Patches ?? []);
        foreach (var instance in plan.Instances)
            if (layout.InstanceSpans.TryGetValue(instance.Id, out var span) && span.Last >= span.First)
                instance.FirstStepId = layout.Lanes[span.Lane][span.First].Id;

        new RouteResolver(d, plan, layout).ResolveRoutes();
        patcher.RewriteRoutes();
        plan.SubstitutedParameters.UnionWith(parameters.Substituted);
        return plan;
    }
}
