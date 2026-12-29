using System.Text.Json;
using FeatureFlow.Model;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Providers.Abstractions;

/// <summary>
/// How artifact records are written and read. Library artifact types (a findings report, a triage) have snake_case keys
/// (RW12) and may be YAML or JSON, since JSON is YAML; the engine's own shapes (evidence) are JSON with the
/// engine's camelCase keys, as M5's evidence already is.
/// </summary>
public static class ArtifactShapes
{
    /// <summary>The engine's shapes: evidence (<see cref="TestEvidence"/> and the rest).</summary>
    public static readonly JsonSerializerOptions Engine = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Library shapes: <see cref="FindingsReport"/>, <see cref="Triage"/>.</summary>
    public static readonly JsonSerializerOptions Library = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Writes a library shape as JSON (which is also YAML).</summary>
    public static string WriteLibrary<T>(T value) => JsonSerializer.Serialize(value, Library);

    /// <summary>
    /// Reads a library shape from YAML or JSON text. Throws <see cref="FormatException"/> when the text does not parse or
    /// does not fit <typeparamref name="T"/>; checking it against its artifact type's schema is the caller's.
    /// </summary>
    public static T ReadLibrary<T>(string text, string what)
    {
        var d = new DiagnosticBag();
        var node = YamlText.Parse(text, what, d);
        if (node is null || d.HasErrors)
            throw new FormatException($"{what} does not parse: {string.Join("; ", d)}");
        try
        {
            return JsonSerializer.Deserialize<T>(YamlWriter.Write(node), Library) ?? throw new FormatException($"{what} is empty");
        }
        catch (JsonException e)
        {
            throw new FormatException($"{what} is not a {typeof(T).Name}: {e.Message}", e);
        }
    }
}
