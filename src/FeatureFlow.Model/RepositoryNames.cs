namespace FeatureFlow.Model;

/// <summary>
/// A repository as a run names it: a name an agent wrote (<c>api</c>, <c>Acme/API</c>) means the one of the
/// run's repositories it equals ignoring case, or that it is the last part of. A name that matches none, or several
/// (<c>api</c> against <c>acme/api</c> and <c>other/api</c>), is kept as written.
/// </summary>
public static class RepositoryNames
{
    public static string As(string written, IReadOnlyList<string> known)
    {
        var matches = known.Where(r => string.Equals(r, written, StringComparison.OrdinalIgnoreCase)
                                       || r.EndsWith("/" + written, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count == 1 ? matches[0] : written;
    }

    /// <summary>
    /// Why work may not be given to the repository <paramref name="written"/>, or null when it is one of the run's: a run tests and
    /// merges only its own repositories, so work in another would be lost.
    /// </summary>
    public static string? Refusal(string written, IReadOnlyList<string> known) =>
        known.Contains(As(written, known))
            ? null
            : $"names repository {written}, which is not one of this run's ({string.Join(", ", known)}); name one of those in full";
}
