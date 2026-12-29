using FeatureFlow.Model;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Interpreter;

/// <summary>
/// A YAML node as block text, for a person or an agent to read.
/// </summary>
internal static partial class YamlBlocks
{
    /// <summary>A node as block YAML text, as <see cref="Lines"/> writes it.</summary>
    public static string BlockYaml(YNode node) => string.Join('\n', Lines(node));

    /// <summary>A node as block YAML lines: maps as <c>key: value</c>, lists as <c>- item</c>, nested two spaces in.</summary>
    static IEnumerable<string> Lines(YNode node) => node switch
    {
        YMap { Entries.Count: > 0 } m => m.Entries.SelectMany(e => Nested(Scalar(e.Key) + ":", e.Value)),
        YSeq { Items.Count: > 0 } q => q.Items.SelectMany(Item),
        _ => [Scalar(node)],
    };

    static IEnumerable<string> Nested(string head, YNode value) =>
        Lines(value).ToList() is var lines && Simple(value) ? [$"{head} {lines[0]}"] : [head, .. lines.Select(l => "  " + l)];

    public static IEnumerable<string> Item(YNode value)
    {
        var lines = Lines(value).ToList();
        return [$"- {lines[0]}", .. lines.Skip(1).Select(l => "  " + l)];
    }

    static bool Simple(YNode node) => node is not (YMap { Entries.Count: > 0 } or YSeq { Items.Count: > 0 });

    static string Scalar(YNode node) =>
        node is YScalar { IsNull: false } s && PlainScalar().IsMatch(s.Text) && !ReservedScalars.Contains(s.Text) ? s.Text : YamlWriter.Write(node);

    static readonly HashSet<string> ReservedScalars = new(StringComparer.OrdinalIgnoreCase) { "true", "false", "null", "yes", "no", "on", "off", "y", "n" };

    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_./-]*(:[A-Za-z0-9_./-]+)*$")]
    private static partial System.Text.RegularExpressions.Regex PlainScalar();
}
