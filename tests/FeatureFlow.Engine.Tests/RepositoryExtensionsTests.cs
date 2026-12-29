using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Testing;

namespace FeatureFlow.Engine.Tests;

/// <summary>What the engine and the agent worker share: making a branch, reading the manifest, and what a provider error means for a step.</summary>
public class RepositoryExtensionsTests
{
    const string Branch = "ff/ticket/t1";

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    readonly InMemoryForge forge = new();
    readonly RepoRef repo;
    readonly InMemoryVcs vcs;

    public RepositoryExtensionsTests()
    {
        repo = forge.CreateRepository("acme/api", new Dictionary<string, string> { ["README.md"] = "api" });
        vcs = new InMemoryVcs(forge);
    }

    string Main => forge.Resolve(repo, "main")!;

    string CommitToBranch() => forge.Commit(repo, Branch, new Dictionary<string, string?> { ["a.txt"] = "a" }, from: "main");

    [Fact]
    public async Task A_missing_branch_is_created_at_the_start()
    {
        var made = await vcs.EnsureBranchAsync(repo, Branch, () => Task.FromResult(Main), Ct);

        Assert.Equal(new EnsuredBranch(Main, true), made.Value);
        Assert.Equal(Main, forge.Resolve(repo, "refs/heads/" + Branch));
    }

    [Fact]
    public async Task An_existing_branch_is_used_without_asking_for_a_start()
    {
        var head = CommitToBranch();

        var found = await vcs.EnsureBranchAsync(repo, Branch, () => throw new InvalidOperationException("not needed"), Ct);

        Assert.Equal(new EnsuredBranch(head, false), found.Value);
    }

    [Fact]
    public async Task A_branch_someone_else_creates_first_is_used_as_it_is()
    {
        var head = "";

        var found = await vcs.EnsureBranchAsync(repo, Branch, () =>
        {
            head = CommitToBranch();
            return Task.FromResult(Main);
        }, Ct);

        Assert.Equal(new EnsuredBranch(head, false), found.Value);
    }

    /// <summary>The remote contradicts itself, so the caller retries; it is not the step's failure.</summary>
    [Fact]
    public async Task A_branch_refused_as_moved_that_does_not_exist_is_tried_again()
    {
        forge.Fail("vcs.Push", new ProviderError("base_moved", "moved"));

        var refused = await vcs.EnsureBranchAsync(repo, Branch, () => Task.FromResult(Main), Ct);

        Assert.Null(refused.Error!.ForStep().Kind);
    }

    [Fact]
    public async Task Any_other_refusal_is_returned()
    {
        forge.Fail("vcs.Push", new ProviderError("rejected", "no"));

        Assert.Equal("rejected", (await vcs.EnsureBranchAsync(repo, Branch, () => Task.FromResult(Main), Ct)).Error?.Reason);
    }

    [Fact]
    public async Task The_manifest_is_read_absent_or_refused_for_a_person()
    {
        var host = new InMemoryCodeHost(forge);
        var absent = await host.ReadManifestAsync(repo, Main, Ct);
        Assert.True(absent.Ok);
        Assert.Null(absent.Value);

        var good = forge.Commit(repo, "main", new Dictionary<string, string?> { [RepositoryManifest.FileName] = "api_version: feature-flow/v1\nkind: repository\n" });
        Assert.NotNull((await host.ReadManifestAsync(repo, good, Ct)).Unwrap());

        var bad = forge.Commit(repo, "main", new Dictionary<string, string?> { [RepositoryManifest.FileName] = "api_version: feature-flow/v1\nkind: repository\ntestTiers: []\n" });
        var (kind, reason) = (await host.ReadManifestAsync(repo, bad, Ct)).Error!.ForStep();
        Assert.Equal(StepOutcome.CannotAnswer, kind);
        Assert.Contains("testTiers", reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("unreachable", null)]
    [InlineData("rate_limited", null)]
    [InlineData("forbidden", StepOutcome.CannotAnswer)]
    [InlineData("unauthenticated", StepOutcome.CannotAnswer)]
    [InlineData("cannot_answer", StepOutcome.CannotAnswer)]
    [InlineData("rejected", StepOutcome.WorkFailed)]
    public void A_provider_error_ends_the_step_or_is_retried(string reason, string? kind)
    {
        var error = new ProviderError(reason, "why");

        Assert.Equal((kind, error.IsConfigurationFault ? error.DescribeFault() : $"{reason}: why"), error.ForStep());
    }
}
