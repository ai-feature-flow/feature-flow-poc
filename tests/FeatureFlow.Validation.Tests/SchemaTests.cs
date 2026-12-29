using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Validation.Tests;

/// <summary>
/// The published JSON Schemas (<c>schemas/</c>) agree with the loader: every object of every schema takes the keys the loader
/// takes there, every list of values is the loader's, and every file of this repository that loads conforms. Run with
/// <c>FF_WRITE_SCHEMAS=1</c> to write the schemas; never edit them by hand.
/// </summary>
public sealed partial class SchemaTests
{
    const string Probe = "zz_probe";

    public static TheoryData<string> Names => [.. Schemas.All.Keys];

    [Theory, MemberData(nameof(Names))]
    public void The_committed_schema_is_the_generated_one(string name)
    {
        var path = Path.Combine(Repository.Root, "schemas", name + ".schema.json");
        var generated = Schemas.Text(Schemas.All[name]);
        if (Environment.GetEnvironmentVariable("FF_WRITE_SCHEMAS") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, generated);
        }

        Assert.True(File.Exists(path) && File.ReadAllText(path).ReplaceLineEndings("\n") == generated,
            $"schemas/{name}.schema.json is not the generated schema: run this test with FF_WRITE_SCHEMAS=1 to write it");
    }

    /// <summary>
    /// Puts an unknown key into each map the schema closes, and an unknown value into each list of values, in an otherwise small
    /// document, and compares the keys or values the loader says it takes with the schema's.
    /// </summary>
    [Theory, MemberData(nameof(Names))]
    public void Each_map_takes_the_keys_and_values_the_loader_takes(string name)
    {
        var schema = Schemas.All[name];
        var problems = new List<string>();
        var compared = 0;
        foreach (var (at, node, place) in Places(schema, schema, name, x => x, []))
        {
            if (node["enum"] is JsonArray values)
            {
                compared++;
                var known = values.OfType<JsonNode>().Select(v => v.GetValue<string>()).ToList();
                var messages = Load(name, place(Probe));
                if (!messages.Any(m => known.All(v => Regex.IsMatch(m, $@"\b{v}\b")) && Listed(m, "must be one of (.+), not") is var listed && (listed is null || listed.SetEquals(known))))
                    problems.Add($"{at}: the schema's values are {string.Join(", ", known)}; the loader says: {string.Join(" | ", messages)}");
            }
            else if (node["additionalProperties"] is JsonValue && node["properties"] is JsonObject properties)
            {
                compared++;
                var document = Smallest(schema, node).AsObject();
                document[Probe] = "x";
                var messages = Load(name, place(document));
                var listed = messages.Select(m => Listed(m, Probe + ".* (?:keys|types|roles|classes) are (.+)$")).FirstOrDefault(k => k is not null);
                if (listed is null || !listed.SetEquals(properties.Select(p => p.Key)))
                    problems.Add($"{at}: the schema's keys are {string.Join(", ", properties.Select(p => p.Key))}; "
                        + $"the loader's are {(listed is null ? "not given: " + string.Join(" | ", messages) : string.Join(", ", listed))}");
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
        Assert.True(compared > 10, $"only {compared} maps and lists were compared");
    }

    static HashSet<string>? Listed(string message, string pattern) =>
        Regex.Match(message, pattern) is { Success: true } match ? [.. match.Groups[1].Value.Split(", ")] : null;

    /// <summary>Every map and list of values in the schema, each definition once, with how to place a value there in a whole document.</summary>
    static IEnumerable<(string At, JsonObject Node, Func<JsonNode, JsonNode> Place)> Places(
        JsonObject root, JsonObject node, string at, Func<JsonNode, JsonNode> place, HashSet<string> seen)
    {
        if (node["$ref"] is { } reference)
        {
            var target = reference.GetValue<string>();
            return seen.Add(target) ? Places(root, Resolve(root, node), target, place, seen) : [];
        }

        // { param: } and { child: } are single values written as a map, which the loader reads whole.
        if (node["properties"] is JsonObject { Count: 1 } single && (single.ContainsKey("param") || single.ContainsKey("child")))
            return [];
        return Inner().Prepend((at, node, place));

        IEnumerable<(string, JsonObject, Func<JsonNode, JsonNode>)> Inner()
        {
            foreach (var (variant, i) in (node["anyOf"]?.AsArray() ?? []).Select((v, i) => (v!.AsObject(), i)))
                foreach (var found in Places(root, variant, $"{at}[{i}]", place, seen))
                    yield return found;
            if (node["items"] is JsonObject items)
                foreach (var found in Places(root, items, $"{at}[]", x => place(new JsonArray(x)), seen))
                    yield return found;
            var children = (node["properties"]?.AsObject() ?? []).Select(p => (p.Key, p.Value!.AsObject()));
            if (node["additionalProperties"] is JsonObject values)
                children = children.Append(("x", values));
            foreach (var (key, child) in children)
                foreach (var found in Places(root, child, $"{at}.{key}", value =>
                {
                    var map = Smallest(root, node).AsObject();
                    map[key] = value;
                    return place(map);
                }, seen))
                    yield return found;
        }
    }

    static JsonObject Resolve(JsonObject root, JsonObject node) =>
        node["$ref"] is { } reference ? root["definitions"]![reference.GetValue<string>().Split('/')[^1]]!.AsObject() : node;

    /// <summary>A small value of the schema's shape: its required keys, and one entry in a list. Text is "x", whatever its pattern.</summary>
    static JsonNode Smallest(JsonObject root, JsonObject node)
    {
        node = Resolve(root, node);
        if (node["const"] is { } constant)
            return constant.DeepClone();
        if (node["enum"] is JsonArray values)
            return values[0]!.DeepClone();
        if (node["anyOf"] is JsonArray variants)
            return Smallest(root, variants[0]!.AsObject());
        switch ((node["type"] is JsonArray types ? types[0] : node["type"])?.GetValue<string>())
        {
            case "object":
                var map = new JsonObject();
                foreach (var key in node["required"]?.AsArray() ?? [])
                    map[key!.GetValue<string>()] = Smallest(root, node["properties"]![key.GetValue<string>()]!.AsObject());
                return map;
            case "array":
                return new JsonArray(node["items"] is JsonObject items ? Smallest(root, items) : "x");
            case "boolean":
                return true;
            case "integer":
                return node["minimum"]!.DeepClone();
            default:
                return "x";
        }
    }

    /// <summary>What the loader says of a document. JSON is YAML, so the document is loaded as written.</summary>
    static IReadOnlyList<string> Load(string schema, JsonNode document)
    {
        var d = new DiagnosticBag();
        var text = document.ToJsonString(new() { WriteIndented = true });
        switch (schema)
        {
            case "installation":
                ConfigurationReader.ReadInstallation(text, "x.yaml", d);
                break;
            case "organisation":
                ConfigurationReader.ReadOrganisation(text, "x.yaml", d);
                break;
            case "repository":
                RepositoryManifest.Read(text, "", "x.yaml", d);
                break;
            default:
                var files = new LibraryFiles(new Dictionary<string, string> { ["library.yaml"] = "name: probe\n", [$"{schema}s/x.yaml"] = text });
                var libraries = new LibrarySet(Library.Library.FromFiles(files, d)!);
                var reference = new LibraryReference("probe", schema + "s", "x");
                _ = schema == "template" ? PlanLoader.LoadTemplate(libraries, reference, d) : PlanLoader.LoadFragment(libraries, reference, d);
                break;
        }

        return [.. d.Select(x => x.Message)];
    }

    // ---- The repository's own files -----------------------------------------------------------

    [GeneratedRegex(@"^kind: (template|fragment|installation|organisation|repository)\b", RegexOptions.Multiline)]
    private static partial Regex Kind();

    /// <summary>Every workflow and configuration file here, so a schema that is stricter than the loader shows.</summary>
    [Fact]
    public void Every_file_of_this_repository_conforms()
    {
        var problems = new List<string>();
        var kinds = new HashSet<string>();
        foreach (var file in new[] { "library", "samples", "deploy", "tests" }.SelectMany(f => Sources(Path.Combine(Repository.Root, f))))
        {
            var text = File.ReadAllText(file);
            if (Kind().Match(text) is not { Success: true } kind)
                continue;
            var schema = Schemas.All[kind.Groups[1].Value];
            kinds.Add(kind.Groups[1].Value);
            if (Problem(schema, schema, YamlText.Parse(text, file, new DiagnosticBag())!.ToPlain(), "") is { } problem)
                problems.Add($"{Path.GetRelativePath(Repository.Root, file)}{problem}");
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
        // No feature-flow.yaml is kept here.
        Assert.Equal(["fragment", "installation", "organisation", "template"], kinds.Order(StringComparer.Ordinal));
    }

    static IEnumerable<string> Sources(string folder) =>
        Directory.EnumerateFiles(folder, "*.yaml").Concat(Directory.EnumerateDirectories(folder)
            .Where(d => Path.GetFileName(d) is not ("bin" or "obj" or "node_modules")).SelectMany(Sources));

    [Theory]
    [InlineData("steps: [{ id: a, action: test.run }]", null)]
    [InlineData("steps: [{ id: a, action: test.run, outcomes: { done: success } }]", ".steps[0]: matches none of the forms")]
    [InlineData("steps: [{ id: a, action: test.run, limits: { attempts: many } }]", ".steps[0]: matches none of the forms")]
    [InlineData("stepz: []", ": needs steps")]
    [InlineData("steps: []\nretries: 2", ": takes no retries")]
    public void A_wrong_file_does_not_conform(string body, string? expected)
    {
        var schema = Schemas.All["template"];
        var text = "api_version: feature-flow/v1\nkind: template\nmetadata: { name: a, level: ticket }\n" + body;
        Assert.Equal(expected, Problem(schema, schema, YamlText.Parse(text, "a.yaml", new DiagnosticBag())!.ToPlain(), ""));
    }

    /// <summary>The first way a value breaks a schema, by the keywords <see cref="Schemas"/> writes; null when it conforms.</summary>
    static string? Problem(JsonObject root, JsonObject schema, object? value, string at)
    {
        schema = Resolve(root, schema);
        if (schema["anyOf"] is JsonArray variants)
            return variants.Any(v => Problem(root, v!.AsObject(), value, at) is null) ? null : $"{at}: matches none of the forms";
        if (schema["const"] is { } constant && constant.ToString() != (value is bool b ? b ? "true" : "false" : value as string))
            return $"{at}: must be {constant}";
        if (schema["enum"] is JsonArray values && !values.Any(v => v?.GetValue<string>() == value as string && value is null or string))
            return $"{at}: must be one of {values.ToJsonString()}";
        var type = value switch { null => "null", string => "string", bool => "boolean", long => "integer", double => "number", IDictionary<string, object?> => "object", _ => "array" };
        if (schema["type"] is { } types && !(types is JsonArray several ? several.Select(t => t!.GetValue<string>()) : [types.GetValue<string>()]).Contains(type))
            return $"{at}: must be {types.ToJsonString()}, not {type}";
        switch (value)
        {
            case string text when schema["pattern"] is { } pattern && !Regex.IsMatch(text, pattern.GetValue<string>()):
                return $"{at}: '{text}' does not match {pattern}";
            case long number when schema["minimum"] is { } minimum && number < minimum.GetValue<int>():
                return $"{at}: must be at least {minimum}";
            case IDictionary<string, object?> map:
                if ((schema["required"]?.AsArray() ?? []).FirstOrDefault(k => !map.ContainsKey(k!.GetValue<string>())) is { } missing)
                    return $"{at}: needs {missing}";
                foreach (var (key, inner) in map)
                    if (schema["properties"]?[key] is JsonObject property)
                    {
                        if (Problem(root, property, inner, $"{at}.{key}") is { } problem)
                            return problem;
                    }
                    else if (schema["additionalProperties"] is JsonValue)
                        return $"{at}: takes no {key}";
                    else if (schema["additionalProperties"] is JsonObject rest && Problem(root, rest, inner, $"{at}.{key}") is { } problem)
                        return problem;
                return null;
            case IList<object?> list when schema["items"] is JsonObject items:
                return list.Select((item, i) => Problem(root, items, item, $"{at}[{i}]")).FirstOrDefault(p => p is not null);
            default:
                return null;
        }
    }
}
