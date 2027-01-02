using System.Text;
using System.Text.Json;
using FeatureFlow.Engine.Actions;
using FeatureFlow.Model.Yaml;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Testing;

namespace FeatureFlow.Engine.Tests;

/// <summary><c>artifact.import</c> and <c>artifact.publish</c> (docs/04 section 12) over the in-memory world.</summary>
public sealed class ArtifactActionTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    static string Outcome(ActionResult r) => r.Report?.Outcome ?? $"{r.Kind}: {r.Reason}";

    static async Task<string> PutAsync(ActionWorld w, string text) => (await w.Store.PutAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), Ct)).Unwrap().Id;

    /// <summary>An artifact an earlier step of the run produced; a step run again replaces what it produced before.</summary>
    static async Task<string> ProducedAsync(ActionWorld w, string step, string name, string text, string? type = null)
    {
        var reference = await PutAsync(w, text);
        w.Artifacts.RemoveAll(a => a.StepId == step && a.Name == name);
        w.Artifacts.Add(new ArtifactEntry(step, name, type, reference));
        return reference;
    }

    static async Task<T> ReadAsync<T>(ActionWorld w, ActionResult r, string name) => JsonSerializer.Deserialize<T>(await w.ReadAsync(r.Report!.Artifacts[name]), Web)!;

    // ---- artifact.import ----

    [Fact]
    public async Task Import_registers_files_at_an_exact_commit_with_their_provenance()
    {
        await using var w = new ActionWorld();
        var commit = w.CommitMain("plans/p1/requirements.yaml", "schema: 1\nitems: []\n");
        w.CommitMain("plans/p1/requirements.yaml", "changed: later\n");

        var result = await w.RunAsync("artifact.import",
            $"{{ repository: acme/api, folder: plans/p1, commit: {commit}, files: [{{ path: requirements.yaml, name: requirements, type: std:artifact_types/requirements }}] }}",
            "import", produces: [new ArtifactSpec(null, "requirements"), new ArtifactSpec(null, "provenance")]);

        Assert.Equal("imported", Outcome(result));
        Assert.Equal("schema: 1\nitems: []\n", await w.ReadAsync(result.Report!.Artifacts["requirements"]));
        var record = await ReadAsync<ImportRecord>(w, result, "provenance");
        Assert.Equal((commit, "plans/p1/requirements.yaml", "requirements"), (record.Commit, record.Files.Single().Path, record.Files.Single().Name));
    }

    [Theory]
    [InlineData("main")]
    [InlineData("abc123")]
    [InlineData("gggggggggggggggggggggggggggggggggggggggg")]
    public async Task Import_refuses_a_commit_that_is_not_a_full_commit_id(string commit)
    {
        await using var w = new ActionWorld();

        var result = await w.RunAsync("artifact.import", $"{{ commit: {commit}, files: [{{ path: README.md, name: readme }}] }}", "import",
            produces: [new ArtifactSpec(null, "readme")]);

        Assert.Equal("cannot_answer", result.Kind);
        Assert.Contains("full commit id", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Import_refuses_a_file_that_does_not_parse_or_is_not_declared_or_escapes_the_repository()
    {
        await using var w = new ActionWorld();
        var commit = w.CommitMain("bad.yaml", "a: [unclosed\n");
        IReadOnlyList<ArtifactSpec> declared = [new ArtifactSpec(null, "plan")];

        var unparsed = await w.RunAsync("artifact.import", $"{{ commit: {commit}, files: [{{ path: bad.yaml, name: plan }}] }}", "a", produces: declared);
        var undeclared = await w.RunAsync("artifact.import", $"{{ commit: {commit}, files: [{{ path: README.md, name: other }}] }}", "b", produces: declared);
        var escaping = await w.RunAsync("artifact.import", $"{{ commit: {commit}, files: [{{ path: ../secrets, name: plan }}] }}", "c", produces: declared);

        Assert.Contains("does not parse", unparsed.Reason, StringComparison.Ordinal);
        Assert.Contains("not an artifact the step declares", undeclared.Reason, StringComparison.Ordinal);
        Assert.Contains("relative path inside the repository", escaping.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Import_refuses_at_run_time_a_file_whose_resolved_type_is_an_evidence_type()
    {
        // A literal evidence type is refused at load (check 12); a type set by an expression is known only when the step runs.
        await using var w = new ActionWorld();
        await w.PinStdAsync();
        var commit = w.CommitMain("results.json", "{}");
        var contract = w.CommitMain("contract.md", "---\nscope_kind: epic\nscope_id: E-1\n---\n# Scope\n\n# Components and responsibilities\n\n# Contracts\n\n# Data and control flow\n\n# Failure handling\n\n# Decisions\n");

        var forged = await w.RunAsync("artifact.import",
            $"{{ commit: {commit}, files: [{{ path: results.json, name: results, type: std:artifact_types/test_results }}] }}", "a",
            produces: [new ArtifactSpec(null, "results")]);
        Assert.Equal("cannot_answer", forged.Kind);
        Assert.Contains("may not import results.json as evidence type std:artifact_types/test_results", forged.Reason, StringComparison.Ordinal);

        // The same lock, a type that is not evidence: imported.
        var allowed = await w.RunAsync("artifact.import",
            $"{{ commit: {contract}, files: [{{ path: contract.md, name: contract, type: std:artifact_types/contract }}] }}", "b",
            produces: [new ArtifactSpec(null, "contract")]);
        Assert.Equal("imported", Outcome(allowed));
    }

    // ---- artifact.publish ----

    // A step declares its record for the success outcome and, separately, for conflict (class blocked).
    static readonly IReadOnlyList<ArtifactSpec> Receipt = [new ArtifactSpec(null, "receipt"), new ArtifactSpec("conflict", "receipt")];

    const string Files = "[{ artifact: contract, path: architecture.md }]";

    /// <summary>Runs the <c>publish</c> step (again), and reads its record.</summary>
    static async Task<Publication> PublishedAsync(ActionWorld w)
    {
        var result = await w.RunAsync("artifact.publish", $"{{ files: {Files} }}", "publish", produces: Receipt);
        Assert.Equal("published", Outcome(result));
        return await ReadAsync<Publication>(w, result, "receipt");
    }

    static PullRequestRef Pr(ActionResult r) => ActionRunAccess.Pr((string)YamlWriter.ReadPlain(r.Report!.Outputs["pull_request"])!);

    [Fact]
    public async Task Publish_writes_one_commit_on_its_own_branch_and_opens_a_pull_request_into_the_default_branch()
    {
        await using var w = new ActionWorld();
        await ProducedAsync(w, "design", "contract", "# Contract v1\n");
        var main = w.Main;

        var result = await w.RunAsync("artifact.publish", $"{{ folder: plans/p1, files: {Files} }}", "publish", produces: Receipt);

        Assert.Equal("published", Outcome(result));
        var record = await ReadAsync<Publication>(w, result, "receipt");
        Assert.Equal(main, w.Main);
        Assert.Equal([main], w.Forge.GetCommit(w.Repo, record.Commit!).Parents);
        Assert.Equal("# Contract v1\n", w.Forge.ReadFile(w.Repo, record.Commit!, "plans/p1/architecture.md"));
        var pr = (await new InMemoryCodeHost(w.Forge).GetPullRequestAsync(Pr(result), Ct)).Unwrap();
        Assert.Equal(("main", record.Branch, PullRequestStates.Open), (pr.Base, pr.Head, pr.State));
        Assert.Equal(("plans/p1/architecture.md", "contract"), (record.Files.Single().Path, record.Files.Single().Artifact));
    }

    [Fact]
    public async Task A_retried_publication_adopts_its_commit_and_pull_request()
    {
        await using var w = new ActionWorld();
        await ProducedAsync(w, "design", "contract", "# Contract v1\n");
        var call = w.Call("artifact.publish", "publish", 1, $"{{ files: {Files} }}", Receipt);

        var first = await w.Actions.RunAsync(call, w.Scope, () => { }, Ct);
        var sandboxes = w.Sandbox.Counts.Created;
        var retried = await w.Actions.RunAsync(call, w.Scope, () => { }, Ct);

        Assert.Equal(("published", "published"), (Outcome(first), Outcome(retried)));
        // The retry writes nothing: memory commits are named by their content, so only the sandbox count shows a second write.
        Assert.Equal(sandboxes, w.Sandbox.Counts.Created);
        Assert.Equal(first.Report!.Outputs["commit"], retried.Report!.Outputs["commit"]);
        Assert.Equal(Pr(first), Pr(retried));
    }

    [Fact]
    public async Task An_action_reads_the_artifact_the_workflow_ranked_first_not_the_first_step_by_id()
    {
        await using var w = new ActionWorld();
        w.Artifacts.Add(new ArtifactEntry("a_repair", "contract", null, await PutAsync(w, "stale"), Rank: 1));
        w.Artifacts.Add(new ArtifactEntry("z_fix", "contract", null, await PutAsync(w, "newest"), Rank: 0));

        var record = await PublishedAsync(w);

        Assert.Equal("newest", w.Forge.ReadFile(w.Repo, record.Commit!, "architecture.md"));
    }

    [Fact]
    public async Task Running_the_step_again_updates_its_open_pull_request_on_the_default_branch_as_it_is_now()
    {
        await using var w = new ActionWorld();
        await ProducedAsync(w, "design", "contract", "# Contract v1\n");
        var first = await PublishedAsync(w);
        w.CommitMain("architecture.md", "# Someone else's edit\n");
        await ProducedAsync(w, "design", "contract", "# Contract v2\n");
        await PublishedAsync(w);
        await ProducedAsync(w, "design", "contract", "# Contract v3\n");

        // The branch holds the second execution's commit, so the third must know every earlier one's.
        var third = await PublishedAsync(w);

        Assert.Equal((first.Branch, first.PullRequest), (third.Branch, third.PullRequest));
        Assert.Equal(third.Commit, w.Forge.Resolve(w.Repo, "refs/heads/" + third.Branch));
        Assert.Equal([w.Main], w.Forge.GetCommit(w.Repo, third.Commit!).Parents);
        Assert.Equal("# Contract v3\n", w.Forge.ReadFile(w.Repo, third.Commit!, "architecture.md"));
    }

    [Fact]
    public async Task A_restarted_run_goes_on_with_the_ended_runs_branch_and_pull_request()
    {
        await using var w = new ActionWorld();
        await ProducedAsync(w, "design", "contract", "# Contract v1\n");
        var first = await PublishedAsync(w);
        await w.RestartAsync();
        await ProducedAsync(w, "design", "contract", "# Contract v2\n");
        var second = await PublishedAsync(w);
        await w.RestartAsync();
        await ProducedAsync(w, "design", "contract", "# Contract v3\n");

        var third = await PublishedAsync(w);

        Assert.Equal((first.Branch, first.PullRequest), (second.Branch, second.PullRequest));
        Assert.Equal((first.Branch, first.PullRequest), (third.Branch, third.PullRequest));
        Assert.Equal("# Contract v3\n", w.Forge.ReadFile(w.Repo, w.Forge.Resolve(w.Repo, "refs/heads/" + first.Branch)!, "architecture.md"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Running_the_step_again_after_its_pull_request_was_merged_or_closed_opens_another(bool merged)
    {
        await using var w = new ActionWorld();
        await ProducedAsync(w, "design", "contract", "# Contract v1\n");
        var first = await PublishedAsync(w);
        var pr = ActionRunAccess.Pr(first.PullRequest!);
        if (merged)
            w.Forge.MergePullRequest(pr);
        else
            (await new InMemoryCodeHost(w.Forge).ClosePullRequestAsync(pr, null, Ct)).Unwrap();
        await ProducedAsync(w, "design", "contract", "# Contract v2\n");

        var second = await PublishedAsync(w);

        Assert.NotEqual(first.PullRequest, second.PullRequest);
        var opened = (await new InMemoryCodeHost(w.Forge).GetPullRequestAsync(ActionRunAccess.Pr(second.PullRequest!), Ct)).Unwrap();
        Assert.Equal((PullRequestStates.Open, second.Commit), (opened.State, opened.HeadRevision));
    }

    [Fact]
    public async Task Files_the_default_branch_already_holds_are_published_without_a_pull_request()
    {
        await using var w = new ActionWorld();
        w.CommitMain("architecture.md", "# Contract\n");
        await ProducedAsync(w, "design", "contract", "# Contract\n");

        var result = await w.RunAsync("artifact.publish", $"{{ files: {Files} }}", "publish", produces: Receipt);

        Assert.Equal(("published", "main already holds these files"), (Outcome(result), result.Report!.NothingToDo));
        var record = await ReadAsync<Publication>(w, result, "receipt");
        Assert.Equal((null, null, null), (record.Commit, record.PullRequest, record.Conflict));
        Assert.Null(w.Forge.Resolve(w.Repo, "refs/heads/" + record.Branch));
    }

    [Fact]
    public async Task A_branch_holding_a_commit_the_step_did_not_make_is_a_conflict_that_says_why_and_is_left_alone()
    {
        await using var w = new ActionWorld();
        await ProducedAsync(w, "design", "contract", "# Contract v1\n");
        var first = await PublishedAsync(w);
        var edited = w.Forge.Commit(w.Repo, "refs/heads/" + first.Branch, new Dictionary<string, string?> { ["architecture.md"] = "# Hand edit\n" });
        await ProducedAsync(w, "design", "contract", "# Contract v2\n");

        var result = await w.RunAsync("artifact.publish", $"{{ files: {Files} }}", "publish", produces: Receipt);

        Assert.Equal("conflict", Outcome(result));
        var record = await ReadAsync<Publication>(w, result, "receipt");
        Assert.Null(record.Commit);
        Assert.Contains("a commit this step did not make", record.Conflict, StringComparison.Ordinal);
        // The summary is what a person sees, whether or not the step keeps the record.
        Assert.Contains(record.Conflict!, result.Report!.Summary, StringComparison.Ordinal);
        Assert.Equal(edited, w.Forge.Resolve(w.Repo, "refs/heads/" + first.Branch));
    }

    [Fact]
    public async Task Publish_refuses_a_path_outside_the_repository()
    {
        await using var w = new ActionWorld();
        await ProducedAsync(w, "design", "contract", "# Contract\n");

        var result = await w.RunAsync("artifact.publish", "{ files: [{ artifact: contract, path: .git/hooks/pre-commit }] }", "publish", produces: Receipt);

        Assert.Equal("cannot_answer", result.Kind);
    }
}
