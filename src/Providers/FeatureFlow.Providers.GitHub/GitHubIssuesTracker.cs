using System.Globalization;
using System.Text.Json.Nodes;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Shared;

namespace FeatureFlow.Providers.GitHub;

/// <summary>
/// The GitHub Issues tracker provider (docs/06 section 3.6), over GitHub's REST API. An issue's key is
/// <c>owner/repo#12</c>; <see cref="IssueSpec.Project"/> is a repository, default the configured one. GitHub Issues has no
/// statuses: the configuration's <c>status_map</c> maps a library status to a label, or to <c>closed</c>, which closes
/// the issue, and a status it does not name is a label of its own name. A transition sets the issue's state and leaves
/// exactly one mapped label on it; a read reports a mapped status only. Hierarchy is GitHub's
/// sub-issues; a link is a comment on the first issue naming the second; there are no custom fields. Creates and comments
/// write the key as a hidden marker in the body and adopt what a retry finds. Agents never hold this identity (F5).
/// </summary>
public sealed class GitHubIssuesTracker(GitHubApi api, string? repository, IReadOnlyDictionary<string, string>? statusMap = null) : ITrackerProvider
{
    /// <summary>The state a library status maps to when it closes the issue rather than labelling it.</summary>
    public const string Closed = "closed";

    static readonly IReadOnlyDictionary<string, string> Permissions = new Dictionary<string, string> { ["issues"] = "write", ["metadata"] = "read" };
    static readonly IReadOnlyDictionary<string, string> ReadPermissions = new Dictionary<string, string> { ["issues"] = "read", ["metadata"] = "read" };

    readonly IReadOnlyDictionary<string, string> map = statusMap ?? new Dictionary<string, string>();

    IEnumerable<string> StatusLabels => map.Values.Where(v => v != Closed);

    public IReadOnlySet<string> MappedStatuses => map.Keys.ToHashSet(StringComparer.Ordinal);

    public ProviderDescription Describe() => new("tracker", "github_issues", "0.1.0");

    public Task<ProviderResult<Unit>> CheckAsync(CancellationToken cancellationToken) => api.CheckAsync(cancellationToken);

    // ---- Keys and markers ----

    sealed record Number(RepoRef Repo, int Value)
    {
        public IssueRef Ref => new($"{Repo.FullName}#{Value.ToString(CultureInfo.InvariantCulture)}");

        public string Path => $"/repos/{Repo.FullName}/issues/{Value.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary><c>owner/repo#12</c>, or <c>#12</c> and <c>12</c> in the configured repository; null when it is neither.</summary>
    Number? Parse(IssueRef issue)
    {
        var key = issue.Key.Trim();
        var hash = key.LastIndexOf('#');
        var repo = hash > 0 ? key[..hash] : repository;
        var text = hash >= 0 ? key[(hash + 1)..] : key;
        if (repo is null || repo.Split('/').Length != 2 || !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0)
            return null;
        return new Number(new RepoRef(repo), n);
    }

    static ProviderException NotFound(IssueRef issue) => ProviderCall.Failure("not_found", $"no issue {issue.Key}");

    RepoRef? Project(string? project) => (project ?? repository) is { } name ? new RepoRef(name) : null;

    static string WithoutMarker(string? body)
    {
        var text = body ?? "";
        return GitHubCodeHost.KeyOf(text) is { } key && text.EndsWith(GitHubCodeHost.Marker(key), StringComparison.Ordinal)
            ? text[..^GitHubCodeHost.Marker(key).Length].TrimEnd('\n')
            : text;
    }

    // ---- Reading ----

    Task<GitHubResponse> Send(RepoRef repo, HttpMethod method, string path, object? body, CancellationToken cancellationToken) =>
        api.SendAsync(repo, method == HttpMethod.Get ? ReadPermissions : Permissions, method, path, body, cancellationToken);

    /// <summary>The issue's JSON (200); a pull request, or an issue GitHub no longer has (404, 410), is <c>not_found</c>.</summary>
    async Task<JsonNode> ReadAsync(Number number, CancellationToken cancellationToken)
    {
        var response = await Send(number.Repo, HttpMethod.Get, number.Path, null, cancellationToken);
        response.Expect(200, "GET the issue");
        var json = response.Json!;
        return json["pull_request"] is not null ? throw NotFound(number.Ref) : json;
    }

    Issue View(Number number, JsonNode json)
    {
        var labels = (json["labels"] as JsonArray ?? []).Select(l => l?["name"]?.GetValue<string>() ?? "").Where(l => l.Length > 0).ToList();
        var state = json["state"]?.GetValue<string>() ?? "open";
        string status;
        if (state == Closed)
            status = map.FirstOrDefault(kv => kv.Value == Closed).Key ?? Closed;
        else
            status = map.FirstOrDefault(kv => kv.Value != Closed && labels.Contains(kv.Value)).Key ?? "open";
        return new Issue(number.Ref, json["title"]?.GetValue<string>() ?? "", WithoutMarker(json["body"]?.GetValue<string>()), status,
            labels.Where(l => !StatusLabels.Contains(l)).ToList(), ParentOf(json), new Dictionary<string, string>(), json["html_url"]?.GetValue<string>());
    }

    /// <summary>The parent from <c>parent_issue_url</c>, <c>https://api.github.com/repos/o/r/issues/5</c>.</summary>
    static IssueRef? ParentOf(JsonNode json)
    {
        if (json["parent_issue_url"]?.GetValue<string>() is not { } url)
            return null;
        var parts = new Uri(url).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts is [.., "repos", var owner, var name, "issues", var n] ? new IssueRef($"{owner}/{name}#{n}") : null;
    }

    public Task<ProviderResult<Issue>> GetIssueAsync(IssueRef issue, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            if (Parse(issue) is not { } number)
                throw NotFound(issue);
            return View(number, await ReadAsync(number, cancellationToken));
        });

    /// <summary>
    /// The issue an earlier create with <paramref name="key"/> made, by the marker in its body; null when the list shows none.
    /// Only the newest hundred are read: what a create being retried made is recent. GitHub's lists lag a create by seconds.
    /// </summary>
    async Task<JsonNode?> CreatedWithAsync(RepoRef repo, string key, CancellationToken cancellationToken)
    {
        var listed = await api.ListAsync(repo, ReadPermissions, $"/repos/{repo.FullName}/issues?state=all&sort=created&direction=desc", j => j as JsonArray,
            cancellationToken, maxPages: 1);
        return listed.FirstOrDefault(j => j["pull_request"] is null && GitHubCodeHost.KeyOf(j["body"]?.GetValue<string>()) == key);
    }

    // ---- Writing ----

    /// <summary>
    /// Adopts an issue in the project whose body carries the key's marker; otherwise creates one (201) and, with a parent,
    /// adds it as the parent's sub-issue (201). A missing parent is <c>not_found</c> and nothing is created. A retry whose
    /// search does not show the first issue makes a duplicate, a rare one that is accepted (docs/06 section 3.6).
    /// </summary>
    public Task<ProviderResult<IssueRef>> CreateAsync(IssueSpec spec, string key, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(spec.Title))
                throw ProviderCall.Failure("validation_failed", "an issue needs a title");
            if (spec.Fields is { Count: > 0 })
                throw ProviderCall.Failure("validation_failed", "GitHub Issues has no custom fields");
            if (Project(spec.Project) is not { } repo)
                throw ProviderCall.Failure("validation_failed", "the issue names no project and no repository is configured");
            Number? parent = null;
            if (spec.Parent is { } parentRef)
            {
                parent = Parse(parentRef) ?? throw NotFound(parentRef);
                await ReadAsync(parent, cancellationToken);
            }

            var existing = await CreatedWithAsync(repo, key, cancellationToken);
            Number number;
            long id;
            if (existing is { } adopted)
            {
                (number, id) = (new Number(repo, adopted["number"]!.GetValue<int>()), adopted["id"]!.GetValue<long>());
                if (parent is null || ParentOf(adopted) == parent.Ref)
                    return number.Ref;
            }
            else
            {
                var body = new Dictionary<string, object> { ["title"] = spec.Title!, ["body"] = GitHubCodeHost.WithMarker(spec.Body ?? "", key) };
                if (spec.Labels is { } labels)
                    body["labels"] = labels;
                var created = await Send(repo, HttpMethod.Post, $"/repos/{repo.FullName}/issues", body, cancellationToken);
                if (created.Code != 201 || created.Json?["number"]?.GetValue<int>() is not { } n || created.Json["id"]?.GetValue<long>() is not { } newId)
                    throw created.Unexpected("POST an issue");
                (number, id) = (new Number(repo, n), newId);
            }

            if (parent is not null)
                await AddSubIssueAsync(parent, id, cancellationToken);
            return number.Ref;
        });

    async Task AddSubIssueAsync(Number parent, long childId, CancellationToken cancellationToken)
    {
        var added = await Send(parent.Repo, HttpMethod.Post, parent.Path + "/sub_issues", new { sub_issue_id = childId, replace_parent = true }, cancellationToken);
        added.Expect(201, "POST a sub-issue");
    }

    /// <summary>Sets what <paramref name="spec"/> gives (200); the body keeps its marker, and given labels keep the issue's status label.</summary>
    public Task<ProviderResult<IssueRef>> UpdateAsync(IssueRef issue, IssueSpec spec, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            if (Parse(issue) is not { } number)
                throw NotFound(issue);
            if (spec.Fields is { Count: > 0 })
                throw ProviderCall.Failure("validation_failed", "GitHub Issues has no custom fields");
            if (spec.Project is { } project && project != number.Repo.FullName)
                throw ProviderCall.Failure("validation_failed", "GitHub cannot move an issue to another repository through this provider");
            var json = await ReadAsync(number, cancellationToken);
            var patch = new Dictionary<string, object>();
            if (spec.Title is { } title)
                patch["title"] = title;
            if (spec.Body is { } body)
                patch["body"] = GitHubCodeHost.KeyOf(json["body"]?.GetValue<string>()) is { } key ? GitHubCodeHost.WithMarker(body, key) : body;
            if (spec.Labels is { } labels)
                patch["labels"] = labels.Concat(Labels(json).Where(StatusLabels.Contains)).Distinct().ToList();
            if (patch.Count > 0)
                await PatchAsync(number, patch, cancellationToken);
            if (spec.Parent is { } parentRef && ParentOf(json) != parentRef)
            {
                if (Parse(parentRef) is not { } parent)
                    throw NotFound(parentRef);
                await ReadAsync(parent, cancellationToken);
                await AddSubIssueAsync(parent, json["id"]!.GetValue<long>(), cancellationToken);
            }

            return number.Ref;
        });

    static List<string> Labels(JsonNode json) =>
        (json["labels"] as JsonArray ?? []).Select(l => l?["name"]?.GetValue<string>() ?? "").Where(l => l.Length > 0).ToList();

    async Task PatchAsync(Number number, object patch, CancellationToken cancellationToken)
    {
        var patched = await Send(number.Repo, HttpMethod.Patch, number.Path, patch, cancellationToken);
        patched.Expect(200, "PATCH the issue");
    }

    /// <summary>
    /// A status's mapped target, else a label of its own name: <c>closed</c> closes the issue; a label reopens it if needed.
    /// Either way the mapped labels other than the target are removed (one PATCH, 200); a label an unmapped status added is
    /// not a mapped one, so a later transition leaves it. An issue already in the status is left as it is.
    /// </summary>
    public Task<ProviderResult<Unit>> TransitionAsync(IssueRef issue, string status, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            var target = map.GetValueOrDefault(status, status);
            if (Parse(issue) is not { } number)
                throw NotFound(issue);
            var read = await ReadAsync(number, cancellationToken);
            var labels = Labels(read);
            var state = read["state"]?.GetValue<string>() ?? "open";
            var wantState = target == Closed ? Closed : "open";
            var wantLabels = labels.Where(l => !StatusLabels.Contains(l)).Concat(target == Closed ? [] : [target]).ToList();
            if (state == wantState && wantLabels.Order(StringComparer.Ordinal).SequenceEqual(labels.Order(StringComparer.Ordinal)))
                return;
            var patch = new Dictionary<string, object> { ["state"] = wantState, ["labels"] = wantLabels };
            if (wantState == Closed)
                patch["state_reason"] = "completed";
            await PatchAsync(number, patch, cancellationToken);
        });

    /// <summary>GitHub Issues has no typed links: a comment on <paramref name="from"/> names <paramref name="to"/>, once per pair and type.</summary>
    public Task<ProviderResult<Unit>> LinkAsync(IssueRef from, IssueRef to, string linkType, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            if (Parse(to) is not { } target)
                throw NotFound(to);
            await ReadAsync(target, cancellationToken);
            (await CommentAsync(from, $"{linkType}: {target.Ref.Key}", $"link/{linkType}/{target.Ref.Key}", cancellationToken)).Unwrap();
        });

    /// <summary>A comment (201) with the key's marker; the issue's comments are searched for the marker first.</summary>
    public Task<ProviderResult<CommentRef>> CommentAsync(IssueRef issue, string body, string key, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            if (Parse(issue) is not { } number)
                throw NotFound(issue);
            await ReadAsync(number, cancellationToken);
            var comments = await api.ListAsync(number.Repo, ReadPermissions, number.Path + "/comments", j => j as JsonArray, cancellationToken);
            if (comments.FirstOrDefault(c => GitHubCodeHost.KeyOf(c["body"]?.GetValue<string>()) == key)?["id"]?.GetValue<long>() is { } existing)
                return new CommentRef(existing.ToString(CultureInfo.InvariantCulture));
            var posted = await Send(number.Repo, HttpMethod.Post, number.Path + "/comments", new { body = GitHubCodeHost.WithMarker(body, key) }, cancellationToken);
            return posted.Code == 201 && posted.Json?["id"]?.GetValue<long>() is { } id
                ? new CommentRef(id.ToString(CultureInfo.InvariantCulture))
                : throw posted.Unexpected("POST a comment");
        });
}
