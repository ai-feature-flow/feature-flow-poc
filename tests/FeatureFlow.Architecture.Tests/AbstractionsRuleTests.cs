using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace FeatureFlow.Architecture.Tests;

/// <summary>
/// <c>Providers.Abstractions</c> holds interfaces, records and their constants (docs/06 section 4), so a provider, a new agent
/// runtime among them, is added without editing it. Two rules on its source: no vendor's name in code (comments may give
/// examples), and no class but static ones, exceptions and those listed, so no base class or transcript reader.
/// </summary>
public class AbstractionsRuleTests
{
    /// <summary>
    /// The vendors each provider package is for, as code would name them. A new package under <c>src/Providers</c> fails the
    /// rule until it is listed here; empty for one that is for no vendor, or whose name is the engine's own word too.
    /// </summary>
    static readonly IReadOnlyDictionary<string, string[]> Vendors = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["ClaudeCode"] = ["claude", "anthropic"],
        ["CopilotCli"] = ["copilot"],
        ["Docker"] = ["docker"],
        ["Git"] = [],
        ["GitHub"] = ["github"],
        ["Jira"] = ["jira", "atlassian"],
        ["Kubernetes"] = ["kubernetes"],
        ["Local"] = ["sqlite"],
        ["Postgres"] = ["postgres"],
        ["S3"] = ["s3", "amazon"],
        ["Slack"] = ["slack"],
        ["Standard"] = [],
        ["StdValidators"] = [],
        ["Testing"] = [],
    };

    /// <summary>The classes with instances that are not exceptions, and why each is no provider's code.</summary>
    static readonly IReadOnlyDictionary<string, string> Classes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["ProviderSet"] = "the configured instances, which the host builds and the engine reads",
    };

    [Fact]
    public void The_abstractions_name_no_vendor_and_hold_no_provider_s_code()
    {
        var folder = Path.Combine(Repository.Root, "src", ReferenceRules.Abstractions);
        var sources = Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(folder, f).Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Select(f => (Path.GetFileName(f), File.ReadAllText(f))).ToList();

        var violations = sources.SelectMany(s => Violations(s.Item1, s.Item2)).ToList();

        Assert.NotEmpty(sources);
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void Every_provider_package_s_vendor_is_listed()
    {
        var packages = Directory.GetDirectories(Path.Combine(Repository.Root, "src", "Providers"))
            .Select(d => Path.GetFileName(d)["FeatureFlow.Providers.".Length..]);

        Assert.Equal(packages.Order(StringComparer.Ordinal), Vendors.Keys.Order(StringComparer.Ordinal));
    }

    /// <summary>The rule's own check: what the package held before, and a vendor's name in each place code can have one, is reported.</summary>
    [Theory]
    [InlineData("public enum TranscriptFormat { CopilotCli }", "CopilotCli")]
    [InlineData("public static class Tokens { public const string GitHubTokenPrefix = \"x\"; }", "GitHubTokenPrefix")]
    [InlineData("public static class Kinds { public const string Default = \"claude_code\"; }", "claude_code")]
    [InlineData("public static class Hints { public static string Of(int n) => $\"docker {n}\"; }", "docker")]
    [InlineData("public abstract class TranscriptReader { }", "class TranscriptReader")]
    [InlineData("sealed class GeminiReader : TranscriptReader { }", "class GeminiReader")]
    public void The_rule_sees_a_vendor_s_name_and_a_provider_s_class(string source, string reported) =>
        Assert.Contains(Violations("Probe.cs", source), v => v.Contains(reported, StringComparison.Ordinal));

    [Theory]
    [InlineData("/// <summary>A CI job (for GitHub Actions, the workflow file).</summary>\npublic sealed record CiJob(string Job);")]
    [InlineData("public static class Kinds { public const string Default = \"one\"; }")]
    [InlineData("public sealed class ProviderException(string message) : Exception(message);")]
    public void The_rule_allows_examples_in_comments_records_constants_and_exceptions(string source) =>
        Assert.Empty(Violations("Probe.cs", source));

    static IEnumerable<string> Violations(string file, string source)
    {
        var root = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: TestContext.Current.CancellationToken).GetRoot();
        foreach (var token in root.DescendantTokens())
            if (Vendors.Values.SelectMany(v => v).FirstOrDefault(v => token.ValueText.Contains(v, StringComparison.OrdinalIgnoreCase)) is { } vendor)
                yield return $"{file}:{Line(token.GetLocation())}: {token.ValueText} names a vendor ({vendor}): it belongs in that provider's package";
        foreach (var type in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            if (!type.Modifiers.Any(SyntaxKind.StaticKeyword) && type.BaseList?.Types[0].Type.ToString() != nameof(Exception) && !Classes.ContainsKey(type.Identifier.Text))
                yield return $"{file}:{Line(type.GetLocation())}: class {type.Identifier.Text}: a base class belongs in {ReferenceRules.Shared}, a provider's class in its package";
    }

    static int Line(Location location) => location.GetLineSpan().StartLinePosition.Line + 1;
}
