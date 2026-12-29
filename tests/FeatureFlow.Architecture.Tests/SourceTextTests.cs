using System.Text.RegularExpressions;

namespace FeatureFlow.Architecture.Tests;

/// <summary>
/// The C# in <c>src</c> reads on its own: no line is longer than <c>.editorconfig</c> sets, and none sends the reader to the
/// decision log, so a comment or a message gives its reason instead.
/// </summary>
public partial class SourceTextTests
{
    const int MaxLineLength = 160;

    /// <summary>The projects whose text has not been rewritten yet. Take a project off when its last line is; never add one.</summary>
    static readonly IReadOnlySet<string> NotDoneYet = new HashSet<string>(StringComparer.Ordinal)
    {
        "FeatureFlow.Api",
        "FeatureFlow.Api.Contracts",
        "FeatureFlow.Engine",
        "FeatureFlow.Engine.Agent",
        "FeatureFlow.Interpreter",
        "FeatureFlow.Model",
        "FeatureFlow.Providers.Abstractions",
        "FeatureFlow.Providers.Contracts",
    };

    [GeneratedRegex(@"\bLOG \d")]
    private static partial Regex LogCitation();

    [Fact]
    public void No_line_is_too_long_or_cites_the_decision_log()
    {
        var src = Path.Combine(Repository.Root, "src");
        var files = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Select(path => (Path: path, Parts: Path.GetRelativePath(src, path).Split(Path.DirectorySeparatorChar)))
            .Where(f => !f.Parts.Any(part => part is "bin" or "obj" or "node_modules") && !NotDoneYet.Contains(f.Parts[0]))
            .ToList();

        var violations = files.SelectMany(f => Violations("src/" + string.Join('/', f.Parts), File.ReadAllLines(f.Path))).ToList();

        Assert.NotEmpty(files);
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    /// <summary>The rule's own check: it reports the file and line of each fault, and nothing at the limit.</summary>
    [Fact]
    public void The_rule_sees_a_long_line_and_a_citation()
    {
        string[] lines = [new('x', MaxLineLength), new('x', MaxLineLength + 1), "// Kept as it was (LOG 12).", "log.Write(\"LOG\");"];

        Assert.Equal(
            ["Probe.cs:2: 161 characters; the limit is 160", "Probe.cs:3: cites the decision log; give the reason instead"],
            Violations("Probe.cs", lines));
    }

    [Fact]
    public void The_editor_is_told_the_same_limit() =>
        Assert.Contains($"max_line_length = {MaxLineLength}", File.ReadAllLines(Path.Combine(Repository.Root, ".editorconfig")));

    static IEnumerable<string> Violations(string file, IEnumerable<string> lines)
    {
        foreach (var (index, line) in lines.Index())
        {
            if (line.Length > MaxLineLength)
                yield return $"{file}:{index + 1}: {line.Length} characters; the limit is {MaxLineLength}";
            if (LogCitation().IsMatch(line))
                yield return $"{file}:{index + 1}: cites the decision log; give the reason instead";
        }
    }
}
