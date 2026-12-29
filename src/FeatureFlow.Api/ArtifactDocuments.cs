using System.Text;
using System.Text.Json;
using FeatureFlow.Api.Contracts;
using FeatureFlow.Model;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Api;

/// <summary>An artifact's bytes read as text, and its text read as a document.</summary>
static class ArtifactDocuments
{
    /// <summary>Bytes as UTF-8 text, or null when they are not text: not UTF-8, or holding a NUL.</summary>
    public static string? TextOf(byte[] bytes)
    {
        try
        {
            var text = new UTF8Encoding(false, true).GetString(bytes);
            return text.Contains('\0', StringComparison.Ordinal) ? null : text.TrimStart('\uFEFF');
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>
    /// Text as a document: YAML or JSON as its data in JSON; Markdown as its body, with its front matter as data where it has
    /// one; anything else as text. <paramref name="format"/> is the declared type's; with none, text that is a JSON object or
    /// list is JSON, text that opens with front matter is Markdown, and the rest is text. A document that does not read in
    /// its format is text.
    /// </summary>
    public static ArtifactDocument DocumentOf(string text, string? format)
    {
        switch (format)
        {
            case "json" or "yaml" when DataOf(text) is { } data:
                return new ArtifactDocument(format, data, null);
            case "markdown":
                return FrontMatterOf(text) is { } parts
                    ? new ArtifactDocument("markdown", parts.Data, parts.Body)
                    : new ArtifactDocument("markdown", null, text);
            case null when text.TrimStart() is ['{' or '[', ..] && JsonText(text):
                return new ArtifactDocument("json", DataOf(text), null);
            case null when FrontMatterOf(text) is { } split:
                return new ArtifactDocument("markdown", split.Data, split.Body);
            default:
                return new ArtifactDocument("text", null, text);
        }
    }

    static bool JsonText(string text)
    {
        try
        {
            using var _ = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>YAML or JSON text as JSON text, or null when it does not parse.</summary>
    static string? DataOf(string text)
    {
        var d = new DiagnosticBag();
        return YamlText.Parse(text, "artifact", d) is { } node && !d.HasErrors ? YamlWriter.Write(node) : null;
    }

    /// <summary>
    /// A Markdown document's front matter (a YAML map between <c>---</c> lines that open it) as JSON text, and the body
    /// after it; null without one.
    /// </summary>
    static (string Data, string Body)? FrontMatterOf(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "---" || Array.FindIndex(lines, 1, l => l.Trim() == "---") is not (> 0 and var close))
            return null;
        var d = new DiagnosticBag();
        return YamlText.Parse(string.Join('\n', lines[1..close]), "front matter", d) is YMap front && !d.HasErrors
            ? (YamlWriter.Write(front), string.Join('\n', lines[(close + 1)..]))
            : null;
    }

    /// <summary>
    /// A document's <c>changes</c>, where a revised document says what is new in it: the top-level list of a YAML or
    /// JSON document, or the front-matter key of a Markdown one; null without one.
    /// </summary>
    public static IReadOnlyList<string>? ChangesOf(ArtifactDocument document)
    {
        if (document.Data is not { } data)
            return null;
        using var json = JsonDocument.Parse(data);
        return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("changes", out var changes)
            && changes.ValueKind == JsonValueKind.Array
            ? changes.EnumerateArray().Select(c => c.ValueKind == JsonValueKind.String ? c.GetString()! : c.GetRawText()).ToList()
            : null;
    }
}
