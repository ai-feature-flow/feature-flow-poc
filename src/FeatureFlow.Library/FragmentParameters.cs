using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Library;

/// <summary>Binds a fragment's parameters and replaces its <c>{ param: }</c> fields with their values (docs/03 section 11).</summary>
sealed class FragmentParameters(DiagnosticBag d)
{
    /// <summary>The parameters substituted so far, as <c>&lt;scope id&gt;|&lt;name&gt;</c>.</summary>
    public HashSet<string> Substituted { get; } = [];

    /// <summary>A fragment loaded on its own: literal defaults are substituted, and other fields stay unbound.</summary>
    public YNode SubstituteDefaults(YNode raw)
    {
        var decls = ReadParameterDecls(raw);
        return Substitute(raw, name => decls.GetValueOrDefault(name) switch
        {
            null => SubstitutionResult.Undeclared,
            { Default: { } dflt } when !dflt.IsSingleKeyMap("expr", out _) => new SubstitutionResult(dflt, false),
            _ => SubstitutionResult.Unbound,
        }, "", null, standalone: true);
    }

    /// <summary>Checks the bindings of a fragment's parameters by a step's <c>use</c>, and returns the lookup that substitutes its <c>{ param: }</c> fields.</summary>
    public Func<string, SubstitutionResult> Bind(YNode raw, string fragment, IReadOnlyDictionary<string, YNode> bindings, SourceLocation at, string useId)
    {
        var decls = ReadParameterDecls(raw);
        foreach (var (key, value) in bindings)
            if (!decls.ContainsKey(key))
                d.Add(Checks.Fragment, $"binds '{key}', which fragment {fragment} does not declare", value.Location, useId);
        foreach (var decl in decls.Values)
            if (decl.Required && decl.Default is null && !bindings.ContainsKey(decl.Name))
                d.Add(Checks.Fragment, $"required parameter '{decl.Name}' of fragment {fragment} is not bound", at, useId);

        return name =>
        {
            if (!decls.TryGetValue(name, out var decl))
                return SubstitutionResult.Undeclared;
            if (bindings.TryGetValue(name, out var bound))
                return new SubstitutionResult(bound, bound.IsSingleKeyMap("expr", out _));
            if (decl.Default is { } dflt)
                return new SubstitutionResult(dflt, dflt.IsSingleKeyMap("expr", out _));
            return SubstitutionResult.Unbound;
        };
    }

    public sealed record SubstitutionResult(YNode? Value, bool IsExpression)
    {
        public static readonly SubstitutionResult Undeclared = new(null, false);
        public static readonly SubstitutionResult Unbound = new(null, false) { NoValue = true };
        public bool NoValue { get; init; }
    }

    static Dictionary<string, ParameterDecl> ReadParameterDecls(YNode raw)
    {
        var result = new Dictionary<string, ParameterDecl>();
        if (raw is YMap map && map["parameters"] is YMap ps)
            foreach (var (key, value) in ps.Entries)
            {
                var m = value as YMap;
                var required = m?["required"] is YScalar rs && rs.AsBool() == true;
                result[key.Text] = new ParameterDecl(key.Text, m?["type"].ScalarText() ?? "string", required, m?["default"], null, key.Location);
            }

        return result;
    }

    /// <summary>
    /// Replaces each <c>{ param: name }</c> with the parameter's literal value (LOG 62). The
    /// <c>parameters</c> section itself is left alone.
    /// </summary>
    public YNode Substitute(YNode raw, Func<string, SubstitutionResult> lookup, string scopeId, string? useId, bool standalone = false)
    {
        YNode Visit(YNode node, bool top)
        {
            switch (node)
            {
                case YMap m when m.IsSingleKeyMap("param", out var nameNode):
                    var name = nameNode.ScalarText() ?? "";
                    var result = lookup(name);
                    Substituted.Add($"{scopeId}|{name}");
                    if (result == SubstitutionResult.Undeclared)
                    {
                        d.Add(Checks.UndeclaredParameter, $"{{ param: {name} }} names a parameter the fragment does not declare", m.Location, useId);
                        return new YUnbound(name, m.Location);
                    }

                    if (result.NoValue || result.Value is null)
                    {
                        if (!standalone)
                            d.Add(Checks.Fragment, $"{{ param: {name} }} has no value: bind '{name}' to a literal", m.Location, useId);
                        return new YUnbound(name, m.Location);
                    }

                    if (result.IsExpression)
                    {
                        d.Add(Checks.Fragment, $"{{ param: {name} }} needs a literal value, but '{name}' is bound to an expression (LOG 62)", m.Location, useId);
                        return new YUnbound(name, m.Location);
                    }

                    return result.Value;
                case YMap m:
                    return new YMap(m.Entries.Select(e =>
                        top && e.Key.Text == "parameters" ? e : new KeyValuePair<YScalar, YNode>(e.Key, Visit(e.Value, false))).ToList(), m.Location);
                case YSeq q:
                    return new YSeq(q.Items.Select(i => Visit(i, false)).ToList(), q.Location);
                default:
                    return node;
            }
        }

        return Visit(raw, true);
    }
}
