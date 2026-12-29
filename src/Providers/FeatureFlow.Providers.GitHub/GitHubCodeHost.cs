using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Shared;

namespace FeatureFlow.Providers.GitHub;

/// <summary>
/// The GitHub code host provider, over GitHub's REST API, with GraphQL where REST has no equivalent (draft state,
/// reverts). Every method maps the success statuses GitHub documents for its endpoints; any other success is
/// <c>unexpected_response</c>, a work error, so it is never retried forever. Creates write the key as a hidden marker
/// in the body, <c>&lt;!-- feature-flow:KEY --&gt;</c>, and adopt what a retry finds.
/// </summary>
public sealed partial class GitHubCodeHost(GitHubApi api) : ICodeHostProvider
{
    static readonly IReadOnlyDictionary<string, string> Permissions = GitHubApi.CodeHostPermissions;
    static readonly IReadOnlyDictionary<string, string> ReadPermissions = GitHubApi.CodeHostReadPermissions;

    public ProviderDescription Describe() => new("code_host", "github", "0.1.0");

    public Task<ProviderResult<Unit>> CheckAsync(CancellationToken cancellationToken) => api.CheckAsync(cancellationToken);

    public static string Marker(string key) => $"<!-- feature-flow:{key} -->";

    internal static string WithMarker(string body, string key) => $"{body}\n\n{Marker(key)}";

    /// <summary>The marker a body carries, or null.</summary>
    internal static string? KeyOf(string? body)
    {
        const string start = "<!-- feature-flow:";
        var at = body?.LastIndexOf(start, StringComparison.Ordinal) ?? -1;
        if (at < 0)
            return null;
        var end = body!.IndexOf(" -->", at, StringComparison.Ordinal);
        return end < 0 ? null : body[(at + start.Length)..end];
    }

    Task<GitHubResponse> Send(RepoRef repo, HttpMethod method, string path, object? body, CancellationToken cancellationToken,
        string accept = "application/vnd.github+json") =>
        api.SendAsync(repo, method == HttpMethod.Get ? ReadPermissions : Permissions, method, $"/repos/{repo.FullName}{path}", body, cancellationToken, accept);

    public Task<ProviderResult<string>> GetDefaultBranchAsync(RepoRef repo, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            var response = await Send(repo, HttpMethod.Get, "", null, cancellationToken);
            return response.Code == 200 && response.Json?["default_branch"]?.GetValue<string>() is { } branch
                ? branch
                : throw response.Unexpected("GET the repository");
        });

    /// <summary>
    /// Read from the branch (classic protection's status checks) and the rules that apply to it (rulesets), both
    /// readable without <c>administration</c>, which the engine never holds. Classic protection's review requirements
    /// are visible only to an administrator: a classically protected branch counts as protected, with the approvals its
    /// rulesets require.
    /// </summary>
    public Task<ProviderResult<BranchProtection>> GetBranchProtectionAsync(RepoRef repo, string branch, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            var info = await Send(repo, HttpMethod.Get, $"/branches/{GitHubApi.EscapePath(branch)}", null, cancellationToken);
            info.Expect(200, "GET the branch");
            var rules = await Send(repo, HttpMethod.Get, $"/rules/branches/{GitHubApi.EscapePath(branch)}?per_page=100", null, cancellationToken);
            rules.Expect(200, "GET the branch's rules");

            var json = info.Json!;
            var list = rules.Json as JsonArray ?? [];
            var checks = new SortedSet<string>(StringComparer.Ordinal);
            if (json["protection"]?["required_status_checks"] is JsonObject classic)
            {
                foreach (var c in classic["contexts"] as JsonArray ?? [])
                    checks.Add(c!.GetValue<string>());
                foreach (var c in classic["checks"] as JsonArray ?? [])
                    checks.Add(c!["context"]!.GetValue<string>());
            }

            var approvals = 0;
            foreach (var rule in list)
            {
                var type = rule?["type"]?.GetValue<string>();
                if (type == "pull_request")
                    approvals = Math.Max(approvals, rule!["parameters"]?["required_approving_review_count"]?.GetValue<int>() ?? 0);
                if (type == "required_status_checks")
                    foreach (var c in rule!["parameters"]?["required_status_checks"] as JsonArray ?? [])
                        checks.Add(c!["context"]!.GetValue<string>());
            }

            var requiresPullRequest = list.Any(r => r?["type"]?.GetValue<string>() == "pull_request");
            var protectedBranch = json["protected"]?.GetValue<bool>() == true || list.Count > 0;
            return new BranchProtection(branch, protectedBranch, requiresPullRequest, approvals, checks.ToList());
        });

    /// <summary>
    /// The reference is resolved to a commit first, so the file and the revision it reports are read at the same
    /// commit even while the branch moves.
    /// </summary>
    public Task<ProviderResult<RepoFile?>> ReadFileAsync(RepoRef repo, string path, string reference, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync<RepoFile?>(async () =>
        {
            var revision = await ResolveAsync(repo, reference, cancellationToken);
            var content = await ReadAtAsync(api, repo, ReadPermissions, path, revision, cancellationToken);
            return content is { } bytes
                ? new RepoFile(path, revision, Encoding.UTF8.GetString(bytes), GitHubApi.Sha256(bytes))
                : null;
        });

    /// <summary>A branch name or revision as the commit it names: 200 with the SHA; 404 or 422 when there is no such commit.</summary>
    async Task<string> ResolveAsync(RepoRef repo, string reference, CancellationToken cancellationToken)
    {
        var response = await OfCommitAsync(repo, reference,
            () => Send(repo, HttpMethod.Get, $"/commits/{GitHubApi.EscapePath(reference)}", null, cancellationToken, "application/vnd.github.sha"));
        return response.Code == 200 && response.Text.Trim() is { Length: 40 } sha ? sha : throw response.Unexpected("GET the commit");
    }

    /// <summary>
    /// A file's bytes at a revision, or null when it does not exist there. The contents API answers 200 with the file
    /// in base64 up to 1 MB, and with an empty content for larger files, which are then read raw. A directory is a
    /// list, refused as <c>validation_failed</c>.
    /// </summary>
    internal static async Task<byte[]?> ReadAtAsync(GitHubApi api, RepoRef repo, IReadOnlyDictionary<string, string> permissions, string path,
        string revision, CancellationToken cancellationToken)
    {
        var at = $"/repos/{repo.FullName}/contents/{GitHubApi.EscapePath(path)}?ref={GitHubApi.Escape(revision)}";
        GitHubResponse response;
        try
        {
            response = await api.SendAsync(repo, permissions, HttpMethod.Get, at, null, cancellationToken);
        }
        catch (ProviderException e) when (e.Error.Reason == "not_found")
        {
            return null;
        }

        response.Expect(200, "GET the file");
        var json = response.Json!;
        if (json is JsonArray || json["type"]?.GetValue<string>() != "file")
            throw ProviderCall.Failure("validation_failed", $"{path} is not a file");
        var encoded = json["content"]?.GetValue<string>() ?? "";
        if (json["encoding"]?.GetValue<string>() == "base64" && (encoded.Length > 0 || json["size"]?.GetValue<long>() == 0))
            return Convert.FromBase64String(encoded.Replace("\n", "", StringComparison.Ordinal));
        var raw = await api.SendAsync(repo, permissions, HttpMethod.Get, at, null, cancellationToken, "application/vnd.github.raw");
        return raw.Code == 200 ? raw.Body : throw raw.Unexpected("GET the raw file");
    }

    /// <summary>
    /// Adopts an open pull request from the same head carrying the key's marker; otherwise creates one (201). GitHub
    /// refuses with 422 a head with nothing the base lacks (<c>validation_failed</c>), and a second open pull request
    /// for the same head and base, which is a <c>conflict</c>.
    /// </summary>
    public Task<ProviderResult<PullRequestRef>> OpenPullRequestAsync(RepoRef repo, PullRequestSpec spec, string key, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            var owner = repo.FullName.Split('/')[0];
            var open = await api.ListAsync(repo, ReadPermissions, $"/repos/{repo.FullName}/pulls?state=open&head={GitHubApi.Escape(owner + ":" + spec.Head)}",
                j => j as JsonArray, cancellationToken);
            if (open.FirstOrDefault(p => KeyOf(p["body"]?.GetValue<string>()) == key) is { } existing)
                return (await UpdatePullRequestAsync(new PullRequestRef(repo, existing["number"]!.GetValue<int>()), spec, cancellationToken)).Unwrap();

            GitHubResponse created;
            try
            {
                created = await Send(repo, HttpMethod.Post, "/pulls",
                    new Dictionary<string, object> { ["title"] = spec.Title, ["body"] = WithMarker(spec.Body, key), ["head"] = spec.Head, ["base"] = spec.Base,
                        ["draft"] = spec.Draft },
                    cancellationToken);
            }
            catch (ProviderException e) when (e.Error.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
            {
                throw ProviderCall.Failure("conflict", e.Error.Message);
            }

            return created.Code == 201 && created.Json?["number"]?.GetValue<int>() is { } number
                ? new PullRequestRef(repo, number)
                : throw created.Unexpected("POST a pull request");
        });

    /// <summary>
    /// Title, body and base through REST (200); draft through GraphQL, the only way GitHub changes it, and only when it
    /// differs. The marker already in the body is kept.
    /// </summary>
    public Task<ProviderResult<PullRequestRef>> UpdatePullRequestAsync(PullRequestRef pullRequest, PullRequestSpec spec, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            var current = await GetRawAsync(pullRequest, cancellationToken);
            var key = KeyOf(current["body"]?.GetValue<string>());
            var body = key is null ? spec.Body : WithMarker(spec.Body, key);
            var patched = await Send(pullRequest.Repo, HttpMethod.Patch, $"/pulls/{pullRequest.Number}",
                new Dictionary<string, object> { ["title"] = spec.Title, ["body"] = body, ["base"] = spec.Base }, cancellationToken);
            patched.Expect(200, "PATCH the pull request");

            if (current["draft"]?.GetValue<bool>() != spec.Draft && current["state"]?.GetValue<string>() == "open")
            {
                var mutation = spec.Draft
                    ? "mutation($id: ID!) { convertPullRequestToDraft(input: { pullRequestId: $id }) { pullRequest { isDraft } } }"
                    : "mutation($id: ID!) { markPullRequestReadyForReview(input: { pullRequestId: $id }) { pullRequest { isDraft } } }";
                await api.GraphQlAsync(pullRequest.Repo, Permissions, mutation, new { id = current["node_id"]!.GetValue<string>() }, cancellationToken);
            }

            return pullRequest;
        });

    async Task<JsonNode> GetRawAsync(PullRequestRef pullRequest, CancellationToken cancellationToken)
    {
        var response = await Send(pullRequest.Repo, HttpMethod.Get, $"/pulls/{pullRequest.Number}", null, cancellationToken);
        return response.Code == 200 ? response.Json! : throw response.Unexpected("GET the pull request");
    }

    /// <summary>The files a pull request changes (200, three pages of 100: the first 300, as GitHub orders them), with GitHub's status for each.</summary>
    public Task<ProviderResult<IReadOnlyList<PullRequestFile>>> ListPullRequestFilesAsync(PullRequestRef pullRequest, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync<IReadOnlyList<PullRequestFile>>(async () =>
        {
            var files = await api.ListAsync(pullRequest.Repo, ReadPermissions, $"/repos/{pullRequest.Repo.FullName}/pulls/{pullRequest.Number}/files",
                j => j as JsonArray, cancellationToken, maxPages: 3);
            return files.Take(300).Select(f => new PullRequestFile(
                f["filename"]!.GetValue<string>(),
                f["status"]?.GetValue<string>() ?? "modified",
                f["additions"]?.GetValue<int>() ?? 0,
                f["deletions"]?.GetValue<int>() ?? 0)).ToList();
        });

    /// <summary>
    /// The pull request (200) and its reviews (200, every page). Each reviewer's latest approval, change request or
    /// dismissal counts; a comment changes nothing, as on GitHub. Its size (additions, deletions, changed files) and
    /// <c>mergeable_state</c> are as GitHub reports them, null where it does not.
    /// </summary>
    public Task<ProviderResult<PullRequestState>> GetPullRequestAsync(PullRequestRef pullRequest, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            var p = await GetRawAsync(pullRequest, cancellationToken);
            var reviews = await api.ListAsync(pullRequest.Repo, ReadPermissions, $"/repos/{pullRequest.Repo.FullName}/pulls/{pullRequest.Number}/reviews",
                j => j as JsonArray, cancellationToken);

            var latest = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var review in reviews)
                if (review["user"]?["login"]?.GetValue<string>() is { } login
                    && review["state"]?.GetValue<string>() is "APPROVED" or "CHANGES_REQUESTED" or "DISMISSED")
                    latest[login] = review["state"]!.GetValue<string>();

            var merged = p["merged"]?.GetValue<bool>() == true || p["merged_at"] is JsonValue;
            var state = merged ? PullRequestStates.Merged : p["state"]?.GetValue<string>() == "closed" ? PullRequestStates.Closed : PullRequestStates.Open;
            return new PullRequestState(
                pullRequest,
                state,
                p["title"]?.GetValue<string>() ?? "",
                p["body"]?.GetValue<string>() ?? "",
                p["head"]!["ref"]!.GetValue<string>(),
                p["head"]!["sha"]!.GetValue<string>(),
                p["base"]!["ref"]!.GetValue<string>(),
                p["draft"]?.GetValue<bool>() == true,
                p["mergeable"] is JsonValue m ? m.GetValue<bool>() : null,
                latest.Where(kv => kv.Value == "APPROVED").Select(kv => kv.Key).Order(StringComparer.Ordinal).ToList(),
                latest.Where(kv => kv.Value == "CHANGES_REQUESTED").Select(kv => kv.Key).Order(StringComparer.Ordinal).ToList(),
                merged ? p["merged_by"]?["login"]?.GetValue<string>() : null,
                merged ? p["merge_commit_sha"]?.GetValue<string>() : null,
                p["html_url"]?.GetValue<string>(),
                p["additions"] is JsonValue additions ? additions.GetValue<int>() : null,
                p["deletions"] is JsonValue deletions ? deletions.GetValue<int>() : null,
                p["changed_files"] is JsonValue changed ? changed.GetValue<int>() : null,
                p["mergeable_state"] is JsonValue mergeableState ? mergeableState.GetValue<string>() : null);
        });

    /// <summary>The comment (201) and the close (200) only while it is open, so a retry adds no second comment.</summary>
    public Task<ProviderResult<Unit>> ClosePullRequestAsync(PullRequestRef pullRequest, string? comment, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            var raw = await GetRawAsync(pullRequest, cancellationToken);
            if (raw["state"]?.GetValue<string>() != "open")
                return;
            if (comment is not null)
            {
                var commented = await Send(pullRequest.Repo, HttpMethod.Post, $"/issues/{pullRequest.Number}/comments", new { body = comment },
                    cancellationToken);
                commented.Expect(201, "POST a comment");
            }

            var closed = await Send(pullRequest.Repo, HttpMethod.Patch, $"/pulls/{pullRequest.Number}", new { state = "closed" }, cancellationToken);
            closed.Expect(200, "PATCH the pull request closed");
        });

    /// <summary>
    /// A merged pull request is reverted by GitHub itself (GraphQL <c>revertPullRequest</c>, as the "Revert" button). An
    /// engine squash leaves its pull request closed and not merged; its revert is built from the squash commit
    /// (<see cref="RevertSquashAsync"/>). A closed pull request with no engine squash, or an open one, is refused with
    /// <c>validation_failed</c>. A revert opened earlier with the key is adopted: pull requests into the base created
    /// since the merge are searched for the marker, newest first.
    /// </summary>
    public Task<ProviderResult<PullRequestRef>> CreateRevertPullRequestAsync(PullRequestRef pullRequest, string key, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            var p = await GetRawAsync(pullRequest, cancellationToken);
            var merged = p["merged_at"] is JsonValue;
            if (!merged && p["state"]?.GetValue<string>() != "closed")
                throw ProviderCall.Failure("validation_failed", $"pull request {pullRequest.Number} is not merged");
            (string Sha, string Parent)? squash = null;
            if (!merged)
            {
                squash = await FindSquashAsync(pullRequest.Repo, p, cancellationToken)
                         ?? throw ProviderCall.Failure("validation_failed", $"pull request {pullRequest.Number} is not merged");
            }

            var since = DateTimeOffset.Parse((merged ? p["merged_at"] : p["closed_at"])!.GetValue<string>(), CultureInfo.InvariantCulture);
            var baseBranch = p["base"]!["ref"]!.GetValue<string>();
            for (var page = 1; page <= 10; page++)
            {
                var list = await Send(pullRequest.Repo, HttpMethod.Get,
                    $"/pulls?state=all&base={GitHubApi.Escape(baseBranch)}&sort=created&direction=desc&per_page=100&page={page}",
                    null, cancellationToken);
                list.Expect(200, "GET the pull requests");
                var items = list.Json as JsonArray ?? [];
                if (items.FirstOrDefault(i => KeyOf(i?["body"]?.GetValue<string>()) == key) is { } existing)
                    return new PullRequestRef(pullRequest.Repo, existing["number"]!.GetValue<int>());
                if (items.Count < 100 || items.Any(i => DateTimeOffset.Parse(i!["created_at"]!.GetValue<string>(), CultureInfo.InvariantCulture) < since))
                    break;
            }

            var title = $"Revert \"{p["title"]?.GetValue<string>()}\"";
            var body = WithMarker($"Reverts #{pullRequest.Number}", key);
            if (squash is { } s)
                return await RevertSquashAsync(pullRequest, p, s.Sha, s.Parent, title, body, cancellationToken);

            const string mutation = """
                mutation($id: ID!, $title: String!, $body: String!) {
                  revertPullRequest(input: { pullRequestId: $id, title: $title, body: $body }) { revertPullRequest { number } }
                }
                """;
            var reverted = await api.GraphQlAsync(pullRequest.Repo, Permissions, mutation, new { id = p["node_id"]!.GetValue<string>(), title, body },
                cancellationToken);
            return reverted["revertPullRequest"]?["revertPullRequest"]?["number"]?.GetValue<int>() is { } number
                ? new PullRequestRef(pullRequest.Repo, number)
                : throw ProviderCall.Failure("unexpected_response", "GitHub's revert answered without a pull request");
        });

    /// <summary>
    /// The engine's squash of a closed pull request: a commit on the base, since the pull request closed, with one parent,
    /// the <c>Feature-Flow-Merge</c> trailer, and exactly the tree of the pull request's head. The tree is the evidence,
    /// as in the VCS's landed check: nothing else can have it.
    /// </summary>
    async Task<(string Sha, string Parent)?> FindSquashAsync(RepoRef repo, JsonNode p, CancellationToken cancellationToken)
    {
        var head = await Send(repo, HttpMethod.Get, $"/git/commits/{GitHubApi.Escape(p["head"]!["sha"]!.GetValue<string>())}", null, cancellationToken);
        var tree = head.Json?["tree"]?["sha"]?.GetValue<string>();
        var since = DateTimeOffset.Parse(p["closed_at"]!.GetValue<string>(), CultureInfo.InvariantCulture).AddHours(-1)
            .ToString("O", CultureInfo.InvariantCulture);
        var commits = await api.ListAsync(repo, ReadPermissions,
            $"/repos/{repo.FullName}/commits?sha={GitHubApi.Escape(p["base"]!["ref"]!.GetValue<string>())}&since={GitHubApi.Escape(since)}",
            j => j as JsonArray, cancellationToken, maxPages: 3);
        var squash = commits.FirstOrDefault(c => c["commit"]?["tree"]?["sha"]?.GetValue<string>() == tree
                                                        && (c["parents"] as JsonArray)?.Count == 1
                                                        && (c["commit"]?["message"]?.GetValue<string>() ?? "").Contains("\nFeature-Flow-Merge: ",
                                                            StringComparison.Ordinal));
        return squash is null
            ? null
            : (squash["sha"]!.GetValue<string>(), squash["parents"]![0]!["sha"]!.GetValue<string>());
    }

    /// <summary>
    /// A squash's revert with the REST API alone: a commit with the squash's parent's tree on top of the squash (201),
    /// merged by GitHub (<c>POST /merges</c>, 201) into a branch <c>revert-&lt;n&gt;-&lt;head&gt;</c> made at the base's
    /// current head. Git's three-way merge, whose base is the squash, gives "the base without the squash". 204 (nothing
    /// to merge) cannot happen for a new revert commit; 409 is a conflict, and the branch is removed. Then the pull
    /// request (201).
    /// </summary>
    async Task<PullRequestRef> RevertSquashAsync(PullRequestRef pullRequest, JsonNode p, string squash, string parent, string title, string body,
        CancellationToken cancellationToken)
    {
        var repo = pullRequest.Repo;
        var baseBranch = p["base"]!["ref"]!.GetValue<string>();
        var parentCommit = await Send(repo, HttpMethod.Get, $"/git/commits/{GitHubApi.Escape(parent)}", null, cancellationToken);
        var undo = await Send(repo, HttpMethod.Post, "/git/commits", new
        {
            message = $"{title}\n\nThis reverts commit {squash}.",
            tree = parentCommit.Json!["tree"]!["sha"]!.GetValue<string>(),
            parents = new[] { squash },
        }, cancellationToken);
        undo.Expect(201, "POST the revert commit");
        var baseHead = await Send(repo, HttpMethod.Get, $"/git/ref/heads/{GitHubApi.EscapePath(baseBranch)}", null, cancellationToken);

        var branch = $"revert-{pullRequest.Number}-{p["head"]!["ref"]!.GetValue<string>()}";
        var baseRevision = baseHead.Json!["object"]!["sha"]!.GetValue<string>();
        try
        {
            await Send(repo, HttpMethod.Post, "/git/refs", new { @ref = "refs/heads/" + branch, sha = baseRevision }, cancellationToken);
        }
        catch (ProviderException e) when (e.Error.Reason == "validation_failed")
        {
            // Left by an attempt that failed before its pull request: ours to reset.
            await Send(repo, HttpMethod.Patch, $"/git/refs/heads/{GitHubApi.EscapePath(branch)}", new { sha = baseRevision, force = true }, cancellationToken);
        }

        var mergeBody = new { @base = branch, head = undo.Json!["sha"]!.GetValue<string>(), commit_message = $"{title} (reverts {squash})" };
        try
        {
            (await Send(repo, HttpMethod.Post, "/merges", mergeBody, cancellationToken)).Expect(201, "POST the revert merge");
        }
        catch (ProviderException)
        {
            // The merge's failure is the one to report, whether or not the branch can be removed.
            await ProviderCall.RunAsync(() => Send(repo, HttpMethod.Delete, $"/git/refs/heads/{GitHubApi.EscapePath(branch)}", null, cancellationToken));
            throw;
        }

        var opened = await Send(repo, HttpMethod.Post, "/pulls",
            new Dictionary<string, object> { ["title"] = title, ["body"] = body, ["head"] = branch, ["base"] = baseBranch }, cancellationToken);
        return opened.Code == 201 && opened.Json?["number"]?.GetValue<int>() is { } number
            ? new PullRequestRef(repo, number)
            : throw opened.Unexpected("POST the revert pull request");
    }

    /// <summary>
    /// A comment on the pull request's conversation (201), with the key's marker. The comments are searched for the marker
    /// first, so a retry after a lost answer adopts the comment it made.
    /// </summary>
    public Task<ProviderResult<CommentRef>> AddCommentAsync(PullRequestRef pullRequest, string body, string key, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            var comments = await api.ListAsync(pullRequest.Repo, ReadPermissions, $"/repos/{pullRequest.Repo.FullName}/issues/{pullRequest.Number}/comments",
                j => j as JsonArray, cancellationToken);
            if (comments.FirstOrDefault(c => KeyOf(c["body"]?.GetValue<string>()) == key)?["id"]?.GetValue<long>() is { } existing)
                return new CommentRef(existing.ToString(CultureInfo.InvariantCulture));

            var posted = await Send(pullRequest.Repo, HttpMethod.Post, $"/issues/{pullRequest.Number}/comments", new { body = WithMarker(body, key) },
                cancellationToken);
            return posted.Code == 201 && posted.Json?["id"]?.GetValue<long>() is { } id
                ? new CommentRef(id.ToString(CultureInfo.InvariantCulture))
                : throw posted.Unexpected("POST a comment");
        });

    /// <summary>
    /// Check runs (200, every page) and commit statuses (200). A check run reported by GitHub Actions is named with
    /// its workflow file, from the run whose check suite it belongs to, so <c>ci.checks</c> can match it to an
    /// expected run; any other app's check has no suite. A commit GitHub does not know is <c>not_found</c>.
    /// </summary>
    public Task<ProviderResult<CheckStatus>> GetCheckStatusAsync(RepoRef repo, string revision, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            if (!GitHubApi.IsRevision(revision))
                throw ProviderCall.Failure("not_found", $"{revision} is not a commit SHA");
            var runs = await OfCommitAsync(repo, revision,
                () => api.ListAsync(repo, ReadPermissions, $"/repos/{repo.FullName}/commits/{revision}/check-runs", j => j["check_runs"] as JsonArray,
                    cancellationToken));
            var statuses = await OfCommitAsync(repo, revision,
                () => Send(repo, HttpMethod.Get, $"/commits/{revision}/status?per_page=100", null, cancellationToken));
            statuses.Expect(200, "GET the commit's statuses");

            var suites = new Dictionary<long, string>();
            if (runs.Any(r => r["app"]?["slug"]?.GetValue<string>() == "github-actions"))
            {
                var workflows = await api.ListAsync(repo, ReadPermissions, $"/repos/{repo.FullName}/actions/runs?head_sha={revision}",
                    j => j["workflow_runs"] as JsonArray,
                    cancellationToken);
                foreach (var w in workflows)
                    if (w["check_suite_id"]?.GetValue<long>() is { } suite && w["path"]?.GetValue<string>() is { } path)
                        suites[suite] = WorkflowName(path);
            }

            var checks = runs.Select(r =>
            {
                var status = r["status"]?.GetValue<string>();
                var state = status == "completed" ? CheckStates.Completed : status == "in_progress" ? CheckStates.InProgress : CheckStates.Queued;
                var suite = r["check_suite"]?["id"]?.GetValue<long>() is { } id && suites.TryGetValue(id, out var name) ? name : null;
                return new CheckRun(r["name"]!.GetValue<string>(), state,
                    state == CheckStates.Completed ? Conclusion(r["conclusion"]?.GetValue<string>()) : null, suite,
                    r["html_url"]?.GetValue<string>());
            }).ToList();
            foreach (var s in statuses.Json?["statuses"] as JsonArray ?? [])
            {
                var state = s!["state"]?.GetValue<string>();
                checks.Add(state == "pending"
                    ? new CheckRun(s["context"]!.GetValue<string>(), CheckStates.InProgress, null, null, s["target_url"]?.GetValue<string>())
                    : new CheckRun(s["context"]!.GetValue<string>(), CheckStates.Completed, state == "success" ? Conclusions.Success : Conclusions.Failure,
                        null,
                        s["target_url"]?.GetValue<string>()));
            }

            return new CheckStatus(revision, checks);
        });

    /// <summary>A read of something of a commit: GitHub's 422 means it has no such commit.</summary>
    static async Task<T> OfCommitAsync<T>(RepoRef repo, string reference, Func<Task<T>> read)
    {
        try
        {
            return await read();
        }
        catch (ProviderException e) when (e.Error.Reason == "validation_failed")
        {
            throw ProviderCall.Failure("not_found", $"no commit {reference} in {repo.FullName}");
        }
    }

    /// <summary>A workflow's name in checks and expected runs: its file name, <c>unit.yml</c> for <c>.github/workflows/unit.yml</c>.</summary>
    public static string WorkflowName(string path) => path[(path.LastIndexOf('/') + 1)..];

    /// <summary>GitHub's conclusions, with <c>startup_failure</c> a failure and <c>stale</c> cancelled.</summary>
    public static string Conclusion(string? conclusion) => conclusion switch
    {
        "success" => Conclusions.Success,
        "failure" or "startup_failure" => Conclusions.Failure,
        "cancelled" or "stale" => Conclusions.Cancelled,
        "skipped" => Conclusions.Skipped,
        "timed_out" => Conclusions.TimedOut,
        "neutral" => Conclusions.Neutral,
        "action_required" => Conclusions.ActionRequired,
        _ => Conclusions.Failure,
    };
}
