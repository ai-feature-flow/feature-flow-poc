namespace FeatureFlow.Providers.Abstractions;

/// <summary>
/// A CI job to trigger: the workflow (for GitHub Actions, the workflow file) and its inputs, as the repository
/// manifest declares them for a tier delegated to CI (docs/04 section 9.1).
/// </summary>
public sealed record CiJobRef(string Workflow, IReadOnlyDictionary<string, string> Inputs);

/// <summary>
/// A CI run: its repository, the CI system's id for it, and the revision it builds. <paramref name="DispatchedAt"/> is when
/// the run was triggered, for a run the engine triggered itself (null otherwise): a provider whose CI system answers
/// a fresh run's lookup "not found" for a while may report it queued until a grace period after it (LOG 500).
/// </summary>
public sealed record CiRunRef(RepoRef Repo, string Id, string Revision, string? Url = null, DateTimeOffset? DispatchedAt = null);

/// <summary>A run's progress (<see cref="CheckStates"/>) and, once completed, its conclusion (<see cref="Conclusions"/>).</summary>
public sealed record CiRunStatus(string State, string? Conclusion);

/// <summary>One job of a completed run, its conclusion, and the link its check carries (<see cref="CheckRun.Url"/>).</summary>
public sealed record CiJobResult(string Name, string Conclusion, string? Url = null);

/// <summary>The formats of result files: test results (<c>trx</c>, <c>junit</c>) and static analysis (<c>sarif</c>).</summary>
public static class ResultFormats
{
    public const string Trx = "trx";
    public const string Junit = "junit";
    public const string Sarif = "sarif";
}

/// <summary>A result file a run produced, copied into the artifact store, unparsed. The engine parses it (docs/04 section 9).</summary>
public sealed record CiResultFile(string Name, string Format, ArtifactRef Content);

/// <summary>A completed run's conclusion, its jobs, and the result files it produced.</summary>
public sealed record CiRunResult(string Conclusion, IReadOnlyList<CiJobResult> Jobs, IReadOnlyList<CiResultFile> Files);

/// <summary>
/// The CI provider (docs/06 section 3.5). Runs are triggered and polled, never awaited. A trigger is not idempotent:
/// the engine records the run it returns, and a trigger retried after a lost answer may start a second run (LOG 147).
/// </summary>
public interface ICiProvider : IProvider
{
    Task<ProviderResult<CiRunRef>> TriggerAsync(RepoRef repo, CiJobRef job, string revision, CancellationToken cancellationToken);

    Task<ProviderResult<CiRunStatus>> GetRunStatusAsync(CiRunRef run, CancellationToken cancellationToken);

    /// <summary>A completed run's result; <c>validation_failed</c> while it is still running.</summary>
    Task<ProviderResult<CiRunResult>> ReadResultsAsync(CiRunRef run, CancellationToken cancellationToken);

    /// <summary>
    /// The log, as plain text, of the job that reported <paramref name="check"/>, copied into the artifact store;
    /// <c>not_found</c> for a check this CI system did not report (a third party's), or whose log is gone.
    /// </summary>
    Task<ProviderResult<ArtifactRef>> ReadLogAsync(RepoRef repo, CheckRun check, CancellationToken cancellationToken);

    /// <summary>
    /// Whether CI is configured for <paramref name="revision"/> at all (for GitHub Actions, any workflow file), so
    /// <c>ci.checks</c> knows to wait a while for a first check (docs/04 section 8.1). Which runs will report is not
    /// predicted: the target branch's required checks say what must pass.
    /// </summary>
    Task<ProviderResult<bool>> HasCiAsync(RepoRef repo, string revision, CancellationToken cancellationToken);
}
