using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Shared;

namespace FeatureFlow.Providers.Jira;

/// <summary>
/// The Jira tracker provider, over Jira Cloud's REST API v3. An issue's key is Jira's (<c>ACME-12</c>);
/// <see cref="IssueSpec.Project"/> is a project key, default the configured one. The configuration's <c>status_map</c>
/// maps a library status to a Jira status name, and a status it does not name is the Jira status of the same name; a
/// transition takes the workflow's transition into that status. Hierarchy is Jira's <c>parent</c>: a child of an epic is
/// created with the configured issue type, a child of any other issue as a subtask. A link is a Jira issue link whose
/// type's name or description matches the library's link type. Text is written as plain paragraphs. A create's
/// idempotency key is a label <c>ff-key-&lt;hash&gt;</c> (JQL finds labels exactly; it is left out of
/// <see cref="Issue.Labels"/>), a comment's a hidden comment property. There are no custom fields. Agents never hold this
/// identity.
/// </summary>
public sealed partial class JiraTracker(JiraApi api, string? project, IReadOnlyDictionary<string, string>? statusMap = null, string issueType = "Task")
    : ITrackerProvider
{
    /// <summary>The prefix of the label that carries a create's idempotency key.</summary>
    public const string MarkerPrefix = "ff-key-";

    /// <summary>The comment property that carries a comment's idempotency key.</summary>
    public const string CommentProperty = "feature-flow";

    const string Fields = "summary,description,status,labels,parent,issuetype";

    readonly IReadOnlyDictionary<string, string> map = statusMap ?? new Dictionary<string, string>();
    readonly Dictionary<string, string> subtaskTypes = new(StringComparer.Ordinal);
    JsonArray? linkTypes;

    public IReadOnlySet<string> MappedStatuses => map.Keys.ToHashSet(StringComparer.Ordinal);

    public ProviderDescription Describe() => new("tracker", "jira", "0.1.0");

    public Task<ProviderResult<Unit>> CheckAsync(CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            var me = await api.SendAsync(HttpMethod.Get, "/rest/api/3/myself", null, cancellationToken);
            me.Expect(200, "GET myself");
        });

    // ---- Keys, markers and text ----

    [GeneratedRegex("^([A-Z][A-Z0-9_]*)-([1-9][0-9]*)$")]
    private static partial Regex KeyPattern();

    static (string Project, int Number)? Parse(IssueRef issue) =>
        KeyPattern().Match(issue.Key.Trim()) is { Success: true } m ? (m.Groups[1].Value, int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)) : null;

    static string Path(string key) => $"/rest/api/3/issue/{Uri.EscapeDataString(key)}";

    static ProviderException NotFound(IssueRef issue) => ProviderCall.Failure("not_found", $"no issue {issue.Key}");

    /// <summary>
    /// The label that marks an issue created with <paramref name="key"/>: labels hold no spaces and at most 255
    /// characters, so the key is hashed.
    /// </summary>
    public static string MarkerLabel(string key) => MarkerPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..20];

    /// <summary>Plain text as Atlassian Document Format: one paragraph per line.</summary>
    public static JsonObject Document(string text) => new()
    {
        ["type"] = "doc",
        ["version"] = 1,
        ["content"] = new JsonArray(text.Split('\n').Select(line => (JsonNode)new JsonObject
        {
            ["type"] = "paragraph",
            ["content"] = line.Length == 0 ? new JsonArray() : new JsonArray(new JsonObject { ["type"] = "text", ["text"] = line }),
        }).ToArray()),
    };

    /// <summary>A document's text: each block on its own line, inline text and hard breaks within it.</summary>
    public static string Text(JsonNode? document)
    {
        var lines = new List<string>();
        Blocks(document, lines);
        return string.Join("\n", lines);

        static void Blocks(JsonNode? node, List<string> lines)
        {
            foreach (var child in node?["content"] as JsonArray ?? [])
            {
                if (child?["type"]?.GetValue<string>() is "paragraph" or "heading" or "codeBlock")
                    lines.Add(Inline(child));
                else
                    Blocks(child, lines);
            }
        }

        static string Inline(JsonNode? node) => string.Concat((node?["content"] as JsonArray ?? []).Select(n => n?["type"]?.GetValue<string>() switch
        {
            "text" => n["text"]?.GetValue<string>() ?? "",
            "hardBreak" => "\n",
            _ => Inline(n),
        }));
    }

    static List<string> Labels(JsonNode json) =>
        (json["fields"]?["labels"] as JsonArray ?? []).Select(l => l?.GetValue<string>() ?? "").Where(l => l.Length > 0).ToList();

    Issue View(JsonNode json)
    {
        var fields = json["fields"]!;
        var key = json["key"]!.GetValue<string>();
        var jiraStatus = fields["status"]?["name"]?.GetValue<string>() ?? "";
        var status = map.FirstOrDefault(kv => string.Equals(kv.Value, jiraStatus, StringComparison.OrdinalIgnoreCase)).Key ?? jiraStatus;
        var parent = fields["parent"]?["key"]?.GetValue<string>() is { } p ? new IssueRef(p) : null;
        return new Issue(new IssueRef(key), fields["summary"]?.GetValue<string>() ?? "", Text(fields["description"]), status,
            Labels(json).Where(l => !l.StartsWith(MarkerPrefix, StringComparison.Ordinal)).ToList(), parent, new Dictionary<string, string>(),
            $"{api.BaseUrl}/browse/{key}");
    }

    // ---- Reading ----

    async Task<JsonNode> ReadAsync(string key, CancellationToken cancellationToken, string fields = Fields)
    {
        var read = await api.SendAsync(HttpMethod.Get, $"{Path(key)}?fields={fields}", null, cancellationToken);
        return read.Code == 200 && read.Json is { } json ? json : throw read.Unexpected("GET the issue");
    }

    public Task<ProviderResult<Issue>> GetIssueAsync(IssueRef issue, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            if (Parse(issue) is null)
                throw NotFound(issue);
            return View(await ReadAsync(issue.Key, cancellationToken));
        });

    /// <summary>
    /// The project's newest issue that an earlier create with <paramref name="key"/> made, by its key label
    /// (<c>POST /search/jql</c>, 200); null when the search shows none. Jira's search index lags a create by seconds.
    /// </summary>
    async Task<IssueRef?> CreatedWithAsync(string inProject, string key, CancellationToken cancellationToken)
    {
        var jql = $"project = {Quote(inProject)} AND labels = {Quote(MarkerLabel(key))} ORDER BY created DESC";
        var body = new JsonObject { ["jql"] = jql, ["maxResults"] = 1, ["fields"] = new JsonArray("summary") };
        var response = await api.SendAsync(HttpMethod.Post, "/rest/api/3/search/jql", body.ToJsonString(), cancellationToken);
        if (response.Code != 200 || response.Json is not { } json)
            throw response.Unexpected("POST search/jql");
        return (json["issues"] as JsonArray)?.FirstOrDefault()?["key"]?.GetValue<string>() is { } found ? new IssueRef(found) : null;
    }

    static string Quote(string value) => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    // ---- Writing ----

    /// <summary>
    /// Adopts the project's issue that carries the key's label; otherwise creates one (201), as a subtask when its parent
    /// is not an epic. A missing parent is <c>not_found</c> and nothing is created. A retry whose search does not show the
    /// first issue makes a duplicate, a rare one that is accepted.
    /// </summary>
    public Task<ProviderResult<IssueRef>> CreateAsync(IssueSpec spec, string key, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(spec.Title))
                throw ProviderCall.Failure("validation_failed", "an issue needs a title");
            if (spec.Fields is { Count: > 0 })
                throw ProviderCall.Failure("validation_failed", "the Jira tracker maps no custom fields");
            if ((spec.Project ?? project) is not { } inProject)
                throw ProviderCall.Failure("validation_failed", "the issue names no project and no project is configured");
            var type = issueType;
            if (spec.Parent is { } parent)
            {
                if (Parse(parent) is null)
                    throw NotFound(parent);
                var read = await ReadAsync(parent.Key, cancellationToken, "issuetype");
                var level = read["fields"]?["issuetype"]?["hierarchyLevel"]?.GetValue<int>() ?? 0;
                if (level < 0)
                    throw ProviderCall.Failure("validation_failed", $"{parent.Key} is a subtask, which cannot have children in Jira");
                if (level == 0)
                    type = await SubtaskTypeAsync(inProject, cancellationToken);
            }

            var existing = await CreatedWithAsync(inProject, key, cancellationToken);
            if (existing is { } adopted)
                return adopted;

            var fields = new JsonObject
            {
                ["project"] = new JsonObject { ["key"] = inProject },
                ["summary"] = spec.Title,
                ["issuetype"] = new JsonObject { ["name"] = type },
                ["description"] = Document(spec.Body ?? ""),
                ["labels"] = new JsonArray((spec.Labels ?? []).Append(MarkerLabel(key)).Distinct().Select(l => (JsonNode)l).ToArray()),
            };
            if (spec.Parent is { } p2)
                fields["parent"] = new JsonObject { ["key"] = p2.Key };
            var created = await api.SendAsync(HttpMethod.Post, "/rest/api/3/issue", new JsonObject { ["fields"] = fields }.ToJsonString(), cancellationToken);
            return created.Code == 201 && created.Json?["key"]?.GetValue<string>() is { } newKey
                ? new IssueRef(newKey)
                : throw created.Unexpected("POST an issue");
        });

    /// <summary>The project's subtask issue type (200 from the project), read once per project.</summary>
    async Task<string> SubtaskTypeAsync(string inProject, CancellationToken cancellationToken)
    {
        if (subtaskTypes.TryGetValue(inProject, out var known))
            return known;
        var read = await api.SendAsync(HttpMethod.Get, $"/rest/api/3/project/{Uri.EscapeDataString(inProject)}", null, cancellationToken);
        read.Expect(200, "GET the project");
        var name = (read.Json?["issueTypes"] as JsonArray ?? []).FirstOrDefault(t => t?["subtask"]?.GetValue<bool>() == true)?["name"]?.GetValue<string>();
        if (name is null)
            throw ProviderCall.Failure("validation_failed",
                $"project {inProject} has no subtask issue type, so an issue that is not an epic cannot have children");
        subtaskTypes[inProject] = name;
        return name;
    }

    /// <summary>Sets what <paramref name="spec"/> gives (204); given labels keep the issue's key label.</summary>
    public Task<ProviderResult<IssueRef>> UpdateAsync(IssueRef issue, IssueSpec spec, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            if (Parse(issue) is not { } parsed)
                throw NotFound(issue);
            if (spec.Fields is { Count: > 0 })
                throw ProviderCall.Failure("validation_failed", "the Jira tracker maps no custom fields");
            if (spec.Project is { } other && other != parsed.Project)
                throw ProviderCall.Failure("validation_failed", "this provider cannot move an issue to another project");
            var read = await ReadAsync(issue.Key, cancellationToken);
            var fields = new JsonObject();
            if (spec.Title is { } title)
                fields["summary"] = title;
            if (spec.Body is { } body)
                fields["description"] = Document(body);
            if (spec.Labels is { } labels)
                fields["labels"] = new JsonArray(labels.Concat(Labels(read).Where(l => l.StartsWith(MarkerPrefix, StringComparison.Ordinal)))
                    .Distinct().Select(l => (JsonNode)l).ToArray());
            if (spec.Parent is { } parent && read["fields"]?["parent"]?["key"]?.GetValue<string>() != parent.Key)
            {
                if (Parse(parent) is null)
                    throw NotFound(parent);
                await ReadAsync(parent.Key, cancellationToken, "issuetype");
                fields["parent"] = new JsonObject { ["key"] = parent.Key };
            }

            if (fields.Count == 0)
                return issue;
            var put = await api.SendAsync(HttpMethod.Put, Path(issue.Key), new JsonObject { ["fields"] = fields }.ToJsonString(), cancellationToken);
            return put.Code == 204 ? issue : throw put.Unexpected("PUT the issue");
        });

    /// <summary>
    /// The workflow's transition into the Jira status the configuration maps the status to, else the one of the same name
    /// (204). An issue already in it is left as it is. One the workflow offers no transition to from here is <c>validation_failed</c>.
    /// </summary>
    public Task<ProviderResult<Unit>> TransitionAsync(IssueRef issue, string status, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            var target = map.GetValueOrDefault(status, status);
            if (Parse(issue) is null)
                throw NotFound(issue);
            var read = await ReadAsync(issue.Key, cancellationToken, "status");
            var current = read["fields"]?["status"]?["name"]?.GetValue<string>() ?? "";
            if (string.Equals(current, target, StringComparison.OrdinalIgnoreCase))
                return;
            var transitions = await api.SendAsync(HttpMethod.Get, Path(issue.Key) + "/transitions", null, cancellationToken);
            transitions.Expect(200, "GET the transitions");
            var list = transitions.Json?["transitions"] as JsonArray ?? [];
            var chosen = list.FirstOrDefault(t => string.Equals(t?["to"]?["name"]?.GetValue<string>(), target, StringComparison.OrdinalIgnoreCase))
                         ?? list.FirstOrDefault(t => string.Equals(t?["name"]?.GetValue<string>(), target, StringComparison.OrdinalIgnoreCase));
            if (chosen?["id"]?.GetValue<string>() is not { } id)
                throw ProviderCall.Failure("validation_failed",
                    $"Jira's workflow offers no transition from '{current}' to '{target}' for {issue.Key} (it offers " +
                    $"{string.Join(", ", list.Select(t => t?["to"]?["name"]?.GetValue<string>()))})");
            var moved = await api.SendAsync(HttpMethod.Post, Path(issue.Key) + "/transitions",
                new JsonObject { ["transition"] = new JsonObject { ["id"] = id } }.ToJsonString(),
                cancellationToken);
            moved.Expect(204, "POST a transition");
        });

    /// <summary>
    /// A Jira issue link (201) of the link type whose name, outward or inward description is <paramref name="linkType"/>
    /// (<c>relates</c> is <c>Relates</c>, <c>blocks</c> is <c>Blocks</c>), reading as <paramref name="from"/> blocks
    /// <paramref name="to"/>. A link of that type between the two already there is left as it is.
    /// </summary>
    public Task<ProviderResult<Unit>> LinkAsync(IssueRef from, IssueRef to, string linkType, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            if (Parse(from) is null)
                throw NotFound(from);
            if (Parse(to) is null)
                throw NotFound(to);
            var types = await LinkTypesAsync(cancellationToken);
            bool Named(JsonNode? t, string field) => string.Equals(t?[field]?.GetValue<string>(), linkType, StringComparison.OrdinalIgnoreCase);
            var type = types.FirstOrDefault(t => Named(t, "name")) ?? types.FirstOrDefault(t => Named(t, "outward") || Named(t, "inward"));
            if (type?["name"]?.GetValue<string>() is not { } typeName)
                throw ProviderCall.Failure("validation_failed",
                    $"Jira has no link type '{linkType}' ({string.Join(", ", types.Select(t => t?["name"]?.GetValue<string>()))})");
            await ReadAsync(to.Key, cancellationToken, "summary");
            var source = await ReadAsync(from.Key, cancellationToken, "issuelinks");
            if ((source["fields"]?["issuelinks"] as JsonArray ?? []).Any(l => l?["type"]?["name"]?.GetValue<string>() == typeName
                    && (l["inwardIssue"]?["key"]?.GetValue<string>() ?? l["outwardIssue"]?["key"]?.GetValue<string>()) == to.Key))
                return;
            // Jira reads a link as "inwardIssue <outward description> outwardIssue": sent so, from blocks to.
            var body = new JsonObject
            {
                ["type"] = new JsonObject { ["name"] = typeName },
                ["inwardIssue"] = new JsonObject { ["key"] = from.Key },
                ["outwardIssue"] = new JsonObject { ["key"] = to.Key },
            };
            var linked = await api.SendAsync(HttpMethod.Post, "/rest/api/3/issueLink", body.ToJsonString(), cancellationToken);
            linked.Expect(201, "POST an issue link");
        });

    async Task<JsonArray> LinkTypesAsync(CancellationToken cancellationToken)
    {
        if (linkTypes is not null)
            return linkTypes;
        var read = await api.SendAsync(HttpMethod.Get, "/rest/api/3/issueLinkType", null, cancellationToken);
        if (read.Code != 200 || read.Json?["issueLinkTypes"] is not JsonArray types)
            throw read.Unexpected("GET the issue link types");
        linkTypes = types;
        return types;
    }

    /// <summary>A comment (201) carrying the key in a hidden comment property; the issue's comments are searched for it first.</summary>
    public Task<ProviderResult<CommentRef>> CommentAsync(IssueRef issue, string body, string key, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            if (Parse(issue) is null)
                throw NotFound(issue);
            var comments = (await CommentsAsync(issue.Key, cancellationToken)).Unwrap();
            if (comments.FirstOrDefault(c => KeyOf(c) == key)?["id"]?.GetValue<string>() is { } existing)
                return new CommentRef(existing);
            var payload = new JsonObject
            {
                ["body"] = Document(body),
                ["properties"] = new JsonArray(new JsonObject { ["key"] = CommentProperty, ["value"] = new JsonObject { ["key"] = key } }),
            };
            var posted = await api.SendAsync(HttpMethod.Post, Path(issue.Key) + "/comment", payload.ToJsonString(), cancellationToken);
            return posted.Code == 201 && posted.Json?["id"]?.GetValue<string>() is { } id
                ? new CommentRef(id)
                : throw posted.Unexpected("POST a comment");
        });

    static string? KeyOf(JsonNode? comment) =>
        (comment?["properties"] as JsonArray ?? []).FirstOrDefault(p => p?["key"]?.GetValue<string>() == CommentProperty)?["value"]?["key"]?.GetValue<string>();

    /// <summary>Every comment on the issue with its properties (200), a hundred a page; a missing issue is <c>not_found</c>.</summary>
    public Task<ProviderResult<List<JsonNode>>> CommentsAsync(string issueKey, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            var all = new List<JsonNode>();
            for (var page = 0; page < 10; page++)
            {
                var read = await api.SendAsync(HttpMethod.Get, $"{Path(issueKey)}/comment?expand=properties&maxResults=100&startAt={all.Count}", null,
                    cancellationToken);
                if (read.Code != 200 || read.Json is not { } json)
                    throw read.Unexpected("GET the comments");
                var items = (json["comments"] as JsonArray ?? []).Where(c => c is not null).ToList();
                all.AddRange(items!);
                if (items.Count == 0 || all.Count >= (json["total"]?.GetValue<int>() ?? 0))
                    break;
            }

            return all;
        });
}
