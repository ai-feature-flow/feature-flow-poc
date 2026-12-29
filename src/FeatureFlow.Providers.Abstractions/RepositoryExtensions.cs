using FeatureFlow.Model;

namespace FeatureFlow.Providers.Abstractions;

/// <summary>A branch's head, and whether <see cref="RepositoryExtensions.EnsureBranchAsync"/> created the branch.</summary>
public sealed record EnsuredBranch(string Head, bool Created);

/// <summary>What the engine and the agent worker both do with a repository, over the providers' own methods.</summary>
public static class RepositoryExtensions
{
    /// <summary>
    /// A branch's head, creating the branch at <paramref name="start"/> (called only then) if it does not exist (docs/04
    /// section 7). When someone else creates it first, theirs is used, as it is now.
    /// </summary>
    public static async Task<ProviderResult<EnsuredBranch>> EnsureBranchAsync(this IVcsProvider vcs, RepoRef repo, string branch, Func<Task<string>> start, CancellationToken ct)
    {
        var reference = "refs/heads/" + branch;
        var found = await vcs.ResolveAsync(repo, reference, ct);
        if (!found.Ok)
            return new(null, found.Error);
        if (found.Value is { } existing)
            return ProviderResult<EnsuredBranch>.Success(new(existing, false));

        var revision = await start();
        var pushed = await vcs.PushAsync(repo, reference, revision, null, null, ct);
        if (pushed.Ok)
            return ProviderResult<EnsuredBranch>.Success(new(revision, true));
        if (pushed.Error!.Reason != "base_moved")
            return new(null, pushed.Error);

        var made = await vcs.ResolveAsync(repo, reference, ct);
        if (!made.Ok)
            return new(null, made.Error);
        return made.Value is { } head
            ? ProviderResult<EnsuredBranch>.Success(new(head, false))
            // An infrastructure reason, so the caller tries again.
            : ProviderResult<EnsuredBranch>.Failure("internal_error", $"{branch} in {repo.FullName} was refused as moved, yet does not exist");
    }

    /// <summary>
    /// The repository manifest at a revision, read through the code host (RW11). Null when the repository has none; one that
    /// does not read is <c>cannot_answer</c>, so the step stops for a person.
    /// </summary>
    public static async Task<ProviderResult<RepositoryManifest?>> ReadManifestAsync(this ICodeHostProvider host, RepoRef repo, string revision, CancellationToken ct)
    {
        var read = await host.ReadFileAsync(repo, RepositoryManifest.FileName, revision, ct);
        if (read.Value is not { } file)
            return new(null, read.Error);
        try
        {
            return ProviderResult<RepositoryManifest?>.Success(
                RepositoryManifest.Parse(file.Content, file.Hash, $"{repo.FullName}:{RepositoryManifest.FileName} at {Revisions.Short(revision)}"));
        }
        catch (FormatException e)
        {
            return ProviderResult<RepositoryManifest?>.Failure(StepOutcome.CannotAnswer, e.Message);
        }
    }
}
