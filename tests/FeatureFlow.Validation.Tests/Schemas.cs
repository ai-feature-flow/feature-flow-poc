using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;

namespace FeatureFlow.Validation.Tests;

/// <summary>
/// Writes the JSON Schemas editors check workflow and configuration files with (<c>schemas/</c>; docs/09 section 2.4), from the
/// loader's own lists of values where it has one. <see cref="SchemaTests"/> holds each object's keys to the loader's. Draft 7 is
/// the newest that every common editor reads.
/// </summary>
public static class Schemas
{
    /// <summary>Each schema by its file name under <c>schemas/</c>.</summary>
    public static IReadOnlyDictionary<string, JsonObject> All { get; } = new Dictionary<string, JsonObject>
    {
        ["template"] = Document("template"),
        ["fragment"] = Document("fragment"),
        ["installation"] = Installation(),
        ["organisation"] = Organisation(),
        ["repository"] = Repository(),
    };

    public static string Text(JsonObject schema) =>
        schema.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }).ReplaceLineEndings("\n") + "\n";

    // ---- Building blocks ----------------------------------------------------------------------

    static JsonObject Of(string type, string? description = null)
    {
        var schema = new JsonObject { ["type"] = type };
        if (description is not null)
            schema["description"] = description;
        return schema;
    }

    static JsonObject Text(string? description = null) => Of("string", description);

    static JsonObject Flag(string? description = null) => Of("boolean", description);

    static JsonObject Whole(int minimum = 0, string? description = null)
    {
        var schema = Of("integer", description);
        schema["minimum"] = minimum;
        return schema;
    }

    static JsonObject OneOf(IEnumerable<string> values, string? description = null)
    {
        var schema = Of("string", description);
        schema["enum"] = Array(values);
        return schema;
    }

    static JsonObject Const(string value) => new() { ["const"] = value };

    static JsonObject Matching(string pattern, string description)
    {
        var schema = Text(description);
        schema["pattern"] = pattern;
        return schema;
    }

    static JsonObject Item(string type) => Matching($"^[a-z][a-z0-9_]*:{type}/[a-z][a-z0-9_]*$", $"A library reference: <library>:{type}/<name>");

    static JsonObject Duration() => Matching("^[0-9]+[smhd]$", "A duration, such as 30m or 4h");

    static JsonObject List(JsonObject items, string? description = null)
    {
        var schema = Of("array", description);
        schema["items"] = items;
        return schema;
    }

    static JsonObject Map(JsonObject values, string? description = null)
    {
        var schema = Of("object", description);
        schema["additionalProperties"] = values;
        return schema;
    }

    /// <summary>A map that takes only these keys; a key ending in <c>!</c> is required.</summary>
    static JsonObject Keys(params (string Key, JsonObject Schema)[] keys)
    {
        var properties = new JsonObject();
        // A copy, so that one schema may serve several maps.
        foreach (var (key, schema) in keys)
            properties[key.TrimEnd('!')] = schema.DeepClone();
        var result = new JsonObject { ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false };
        if (keys.Any(k => k.Key.EndsWith('!')))
            result["required"] = Array(keys.Where(k => k.Key.EndsWith('!')).Select(k => k.Key.TrimEnd('!')));
        return result;
    }

    static JsonObject AnyOf(params IEnumerable<JsonObject> schemas) => new() { ["anyOf"] = new JsonArray([.. schemas]) };

    static JsonObject Defined(string name) => new() { ["$ref"] = $"#/definitions/{name}" };

    static JsonArray Array(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode)v)]);

    static JsonObject Root(string kind, string title, params (string Key, JsonObject Schema)[] keys)
    {
        var schema = new JsonObject { ["$schema"] = "http://json-schema.org/draft-07/schema#", ["title"] = title };
        foreach (var (key, value) in Keys([("api_version!", Const(LibraryItemReader.ApiVersion)), ("kind!", Const(kind)), .. keys]).ToList())
            schema[key] = value?.DeepClone();
        return schema;
    }

    // ---- Templates and fragments (docs/03) ----------------------------------------------------

    static JsonObject Document(string kind)
    {
        var fragment = kind == "fragment";
        List<(string, JsonObject)> metadata =
        [
            ("name!", Text("The file's name, without .yaml")),
            ("description", Text()),
            ("deprecated", Keys(("replacement!", Item(kind + "s")), ("reason", Text()))),
            ("branch_pattern", Text("How the run's work branches are named, such as ff/{{ run.level }}/{{ params.ticket_id }}")),
        ];
        if (!fragment)
            metadata.AddRange(
            [
                ("level!", Text("The level a run of this template is at, such as ticket")),
                ("tracker_parameter", Text("The declared string parameter that holds the run's tracker issue")),
                ("multi_repository_template", Item("templates")),
            ]);

        List<(string, JsonObject)> keys =
        [
            ("metadata!", Keys([.. metadata])),
            ("parameters", Map(Keys(("type!", OneOf(DocumentReader.ParameterTypes)), ("required", Flag()), ("default", []), ("description", Text())))),
            ("artifact_types", List(Item("artifact_types"), "The library types the steps may use")),
            ("budget", Keys(("max_work_items", Whole(description: "The most descendant runs the run tree may create")))),
            ("defaults", Keys(
                ("routes", Keys(
                    ("by_class", Keys([.. Classes.Select(c => (c, Defined("target")))])),
                    ("by_outcome", Map(Defined("target"))))),
                ("limits", Defined("limits")))),
            ("steps!", List(Defined("step"))),
        ];
        if (fragment)
            keys.Add(("exits!", Outcomes("Each exit's class, or ~ for an exit the caller must route")));

        var schema = Root(kind, $"Feature Flow {kind}", [.. keys]);
        schema["definitions"] = Definitions();
        if (fragment)
            AllowParameters(schema);
        return schema;
    }

    static IReadOnlyList<string> Classes => [.. Enum.GetValues<OutcomeClass>().Where(c => c != OutcomeClass.None).Select(c => c.Name())];

    static JsonObject Outcomes(string description) => Map(new JsonObject { ["enum"] = new JsonArray([.. Classes.Select(c => (JsonNode)c), null]) }, description);

    static JsonObject Definitions()
    {
        var definitions = new JsonObject
        {
            ["step"] = AnyOf(StepReader.FormKeys.Select(f => Defined($"{f}_step"))),
            ["target"] = AnyOf([Text("A step id"), List(AnyOf(Directives(guarded: true)), "Guarded targets: the first whose when is true"), .. Directives(guarded: false)]),
            ["limits"] = Keys(
                ("attempts", Whole()), ("timeout", Duration()), ("correction_turns", Whole()),
                ("questions", Keys(("max", Whole()), ("timeout", Duration()))), ("races", Whole())),
            ["tracker"] = Keys(("on_start", Text("The status when the step starts")), ("on", Map(Text(), "The status for each outcome"))),
            ["produced"] = List(Keys(("name!", Text()), ("type!", Item("artifact_types")))),
        };
        foreach (var form in StepReader.FormKeys)
        {
            definitions[$"{form}_step"] = Step(form, withId: true);
            // A for_each's one step takes its id from the for_each.
            definitions[$"{form}_item"] = Step(form, withId: false);
        }

        return definitions;
    }

    static IEnumerable<JsonObject> Directives(bool guarded)
    {
        (string, JsonObject)[] when = guarded ? [("when", Text("A CEL expression; absent on the fallback"))] : [];
        yield return Keys([.. when, ("to!", Defined("target")), ("clean_up", Flag())]);
        yield return Keys([.. when, ("end!", OneOf(StepReader.EndStatuses))]);
        yield return Keys([.. when, ("escalate!", new JsonObject { ["const"] = true }), ("type", Text("The decision type raised")), ("prompt", Item("prompts"))]);
        yield return Keys([.. when, ("exit!", Text("One of the fragment's exits"))]);
    }

    static JsonObject Step(string form, bool withId)
    {
        List<(string, JsonObject)> keys = withId ? [("id!", Matching(StepReader.SnakeCase().ToString(), "Unique in the document, snake_case"))] : [];
        keys.AddRange(
        [
            ("name", Text("A label for people, and what a sibling branch's depends_on names")),
            (form + "!", Form(form)),
            ("with", Of("object", "Inputs: literals, { expr: <cel> } or { from_artifact: <name> }")),
            ("routes", Map(Defined("target"), form == "use" ? "The target of each exit" : "The target of each outcome")),
            ("protected", Flag()),
            ("tracker", Defined("tracker")),
        ]);
        if (form == "use")
            return Keys([.. keys]);

        var from = AnyOf(OneOf(["current", "previous", "parent", "root"]), Keys(("child!", Text("The step that ran the child"))));
        keys.AddRange(
        [
            ("depends_on", List(Text(), "On a branch of a parallel: the names of the branches that must succeed first")),
            ("produces", AnyOf(Defined("produced"), Map(Defined("produced"), "The artifacts of each outcome"))),
            ("consumes", List(Keys(("name!", Text()), ("from", from), ("optional", Flag()), ("type", Item("artifact_types"))))),
            ("outputs", Map(Keys(("type!", OneOf(StepReader.OutputTypes)), ("description", Text())))),
            ("limits", Defined("limits")),
            ("repository", Value("The repository the step works on, or { expr: <cel> }")),
        ]);
        if (form is "agent" or "decision")
            keys.AddRange(
            [
                ("outcomes", Outcomes("Each outcome's class, or ~ for an outcome no default routes")),
                ("verdicts", Map(Keys(("accept", List(Text())), ("reject", List(Text()))), "What each artifact's outcomes mean")),
            ]);
        if (form == "decision")
            keys.Add(("ratifies", Map(List(Text()), "The artifacts the outcome that approves the plan ratifies")));
        return Keys([.. keys]);
    }

    static JsonObject Value(string description) => new() { ["type"] = Array(["string", "object"]), ["description"] = description };

    static JsonObject Form(string form) => form switch
    {
        "agent" => Keys(
            ("role!", Item("roles")), ("task!", Item("tasks")), ("skills", List(Item("skills"))),
            ("write_access", OneOf(WriteAccess.Levels, "May only tighten the role's")),
            ("context", OneOf(["full", "none"], "Whether the agent is shown earlier steps' summaries")),
            ("planning", Keys(("targets", List(OneOf(["self", "parent"]))), ("templates", List(Item("templates"))))),
            ("push", Flag()), ("on_uncommitted", OneOf(["commit", "fail"]))),
        "decision" => Keys(
            ("type!", Text("A decision type a library declares")), ("prompt", Item("prompts")),
            ("auto", Text("The outcome to choose without a person, where policy allows")),
            ("session", Keys(
                ("repository", Value("The workspace repository, or { expr: <cel> }")), ("folder", Value("The workspace folder, or { expr: <cel> }")),
                ("files!", List(Keys(("path!", Text()), ("name!", Text()), ("type!", Item("artifact_types"))))),
                ("checks_from", List(Text(), "The later steps whose checks the person may run"))))),
        // Offered, not required: a host may register actions of its own.
        "action" => new JsonObject { ["type"] = "string", ["examples"] = Array(ActionRegistry.Default.All.Select(a => a.Name)) },
        "parallel" => Keys(
            ("branches", List(Defined("step"))), ("join", AnyOf(OneOf(["all", "any"]), Whole(1))), ("max_concurrency", Whole())),
        "for_each" => Keys(
            ("items!", new JsonObject { ["type"] = Array(["array", "object"]), ["description"] = "A list, or { expr: <cel> }" }),
            ("mode", OneOf(["parallel", "chain"])), ("max_concurrency", Whole()),
            ("step!", AnyOf([.. StepReader.FormKeys.Select(f => Defined($"{f}_item")), List(Defined("step"))]))),
        "use" => Item("fragments"),
        _ => throw new ArgumentException(form),
    };

    /// <summary>In a fragment, <c>{ param: name }</c> may stand for any field of a step (docs/03 section 11).</summary>
    static void AllowParameters(JsonObject schema)
    {
        var definitions = schema["definitions"]!.AsObject();
        foreach (var (_, definition) in definitions.ToList())
            Walk(definition!);
        Walk(schema["properties"]!["defaults"]!);
        definitions["param"] = Keys(("param!", Text("The fragment parameter whose value goes here")));

        static void Walk(JsonNode node)
        {
            if (node is JsonArray variants)
                foreach (var variant in variants)
                    Walk(variant!);
            if (node is not JsonObject map)
                return;
            foreach (var key in new[] { "anyOf", "items", "additionalProperties" })
                if (map[key] is { } inner)
                    Walk(inner);
            if (map["properties"] is not JsonObject properties)
                return;
            foreach (var (key, value) in properties.ToList())
            {
                Walk(value!);
                properties[key] = null;
                properties[key] = AnyOf(value!.AsObject(), Defined("param"));
            }
        }
    }

    // ---- Configuration (docs/07) --------------------------------------------------------------

    static JsonObject Secret() => Text("The name of a secret, never its value");

    static JsonObject Installation()
    {
        (string, JsonObject)[] signedIn = [("actor", Text()), ("roles", List(OneOf(ConfigurationReader.PeopleRoleNames)))];
        var schema = Root("installation", "Feature Flow installation",
            ("temporal", Keys(
                ("address", Text()), ("namespace", Text()), ("task_queue", Text()),
                ("continue_as_new_events", Whole((int)ConfigurationReader.MinimumHandOverEvents)),
                ("payload_codec", Keys(("name!", OneOf(["aes_gcm"])), ("key_ref!", Secret()))))),
            ("providers", Keys([.. ConfigurationReader.ProviderTypes.Select(t => (t, Defined("provider_type")))])),
            ("api", Keys(("auth", AnyOf(
                Keys([("mode!", Const("local_token")), ("token_ref!", Secret()), .. signedIn]),
                Keys([("mode!", Const("oidc")), ("issuer!", Text()), ("audience!", Text()), ("role_claim", Text()), ("actor_claim", Text()), ("token_ref", Secret()), .. signedIn]),
                Keys([("mode!", Const("none")), .. signedIn]))))),
            ("defaults", Keys(("limits", Keys(("attempts", Whole()), ("races", Whole()))))),
            ("agent_worker", Keys(
                ("listen", Text()), ("urls", List(Text())), ("model_base_url", Text()), ("token_key_ref", Secret()), ("sandbox_client", Text()))),
            ("observability", Keys(("otlp_endpoint!", Text()))),
            ("development", Flag("Allows the test doubles")));
        // An instance's settings are its provider's own, so any key is taken.
        var instance = Of("object");
        instance["properties"] = new JsonObject { ["provider"] = Text("The provider that serves the instance; default, the instance's name") };
        schema["definitions"] = new JsonObject
        {
            ["provider_type"] = Keys(("default", Text("The instance used unless a setting names another")), ("dry_run", Text("The instance a dry run uses")), ("instances", Map(instance))),
        };
        return schema;
    }

    static JsonObject Organisation()
    {
        var schema = Root("organisation", "Feature Flow organisation",
            ("name!", Text()),
            ("libraries", List(AnyOf(
                Keys(("source!", Const("directory")), ("name!", Text()), ("path!", Text())),
                Keys(("source!", Const("git")), ("name!", Text()), ("repository!", Text()), ("ref", Text("A branch or tag")), ("path", Text("A folder inside the repository")))))),
            ("policy", Keys(
                ("approval", List(Keys(
                    ("match!", Text("A decision type, or a pattern with *")), ("roles!", People()), ("min_count", Whole(1)), ("from_chat", Flag()), ("auto", Defined("cap"))))),
                ("admin_includes_approver", Flag()),
                ("attempts", Keys(("ceiling", Attempts()), ("hard_ceiling", Attempts()))),
                ("planning", Keys(("allowed_roles", List(Text())), ("levels", Map(OneOf(["approve", "autonomous"]), "Whether agents plan without a person, for each level; approve when not named")))),
                ("merge", Keys(
                    ("require_checks", Defined("cap")), ("require_tested", Defined("cap")),
                    ("default_branch", Keys(("engine_may_merge", List(Text(), "Repository patterns, such as acme/poc-*")), ("require_protection", Flag()))))),
                ("budgets", Keys(("max_work_items", Keys(("ceiling!", Whole(1)))))),
                ("overrides", Keys([.. Overrides.Configurable.Select(k => (k, People()))])))),
            ("roles", Defined("people_roles")),
            ("library_overrides", Map(Text("The role, task or prompt used in its place"))),
            ("role_mapping", Map(Keys(("agent_runtime!", Text()), ("model", Text())), "The runtime and model of each library agent role, and of default")),
            ("notifications", Keys(
                ("routing", Map(Keys(("channel!", Text())))), ("events", List(Text())), ("reminder_interval", Text("A duration of at least 1m")))),
            ("teams", Map(Keys(
                ("repositories!", List(Text(), "Repository patterns, such as acme/payments-*")),
                ("policy", Keys(("approval", List(Keys(("match!", Text()), ("min_count!", Whole(1))))))),
                ("roles", Defined("people_roles"))))));
        schema["definitions"] = new JsonObject
        {
            ["cap"] = AnyOf(Flag(), Keys(("value!", Flag()), ("locked", Flag()))),
            ["people_roles"] = Keys([.. ConfigurationReader.PeopleRoleNames.Select(r => (r, Keys(("idp_groups!", List(Text())))))]),
        };
        return schema;

        static JsonObject People() => List(OneOf(ConfigurationReader.PeopleRoleNames));
        static JsonObject Attempts() => Keys(("per_step", Whole()), ("per_run", Whole()));
    }

    static JsonObject Repository()
    {
        return Root("repository", "Feature Flow repository manifest",
            ("environment", Keys(("image!", Text("The image the repository's sandboxes are made from")))),
            ("setup", Commands()),
            ("after_changes", Commands()),
            ("test_tiers", List(Keys(
                ("name!", Text()), ("tags", List(Text())), ("command", Text()),
                ("result", Keys(("format!", OneOf(["trx", "junit"])), ("path!", Text()))),
                ("targets", List(OneOf(["sandbox", "local", "ci"]))),
                ("ci", Keys(("job!", Text("For GitHub Actions, the workflow file")), ("instance", Text()))),
                ("prerequisites", Keys(("env", List(Text()))))))),
            ("static_analysis", Keys(("analyser!", OneOf(["sarif", "sonarcloud", "none"])), ("command", Text()), ("sarif_path", Text()))),
            ("integration_environment", Keys(("image", Text()), ("start", Text()), ("health", Text()), ("port", Whole()), ("ready_timeout", Text()))));

        static JsonObject Commands() => Keys(("commands", List(Text())));
    }
}
