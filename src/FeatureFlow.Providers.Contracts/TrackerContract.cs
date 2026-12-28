using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Providers.Contracts;

/// <summary>
/// The tracker provider's contract (docs/06 section 3.6): idempotent creates and comments, partial updates, transitions by
/// library status name, idempotent links, and search. A provider's test project subclasses it; each test makes its own
/// issues with unique keys and labels, so it can run against a shared real tracker.
/// </summary>
public abstract class TrackerContract : ContractBase
{
    protected abstract ITrackerProvider Tracker { get; }

    /// <summary>Two library statuses the provider's configuration maps, such as <c>in_progress</c> and <c>done</c>; a subclass configures its provider's <c>status_map</c> to map them.</summary>
    protected abstract (string First, string Second) Statuses { get; }

    /// <summary>The bodies of an issue's comments, read from the tracker as a person would see them.</summary>
    protected abstract Task<IReadOnlyList<string>> CommentsAsync(IssueRef issue);

    /// <summary>Unique within this test instance, so tests never see each other's issues.</summary>
    protected readonly string Unique = "ff-contract-" + Guid.NewGuid().ToString("N")[..12];

    Task<ProviderResult<IssueRef>> CreateAsync(string key, string title = "A ticket", IssueRef? parent = null) =>
        Tracker.CreateAsync(new IssueSpec(title, "The body.", [Unique], parent), $"{Unique}-{key}", Ct);

    /// <summary>Searches until <paramref name="count"/> issues are found, for up to a minute: a real tracker's search lags a create by seconds.</summary>
    async Task<IReadOnlyList<IssueRef>> SearchAsync(IssueQuery query, int count)
    {
        for (var tries = 1; ; tries++)
        {
            var found = Ok(await Tracker.SearchAsync(query, Ct));
            if (found.Count == count || tries == 60)
                return found.Select(i => i.Ref).ToList();
            await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        }
    }

    [Fact]
    public async Task Creating_again_with_one_key_once_search_shows_the_first_creates_no_other()
    {
        var first = Ok(await CreateAsync("twice"));
        Assert.Equal([first], await SearchAsync(new IssueQuery(Marker: $"{Unique}-twice"), 1));

        var second = Ok(await CreateAsync("twice", "Retried"));

        Assert.Equal(first, second);
        Assert.Equal([first], await SearchAsync(new IssueQuery(Label: Unique), 1));
    }

    [Fact]
    public async Task A_created_issue_reads_back_with_its_title_body_labels_and_parent()
    {
        var parent = Ok(await CreateAsync("parent", "The epic"));
        var child = Ok(await CreateAsync("child", "The ticket", parent));

        var issue = Ok(await Tracker.GetIssueAsync(child, Ct));

        Assert.Equal((child, "The ticket", "The body."), (issue.Ref, issue.Title, issue.Body));
        Assert.Contains(Unique, issue.Labels);
        Assert.Equal(parent, issue.Parent);
    }

    [Fact]
    public async Task An_unknown_issue_is_not_found()
    {
        Refused(await Tracker.GetIssueAsync(new IssueRef(Unique + "-404"), Ct), "not_found");
    }

    [Fact]
    public async Task An_update_changes_only_what_it_gives()
    {
        var issue = Ok(await CreateAsync("update"));

        Ok(await Tracker.UpdateAsync(issue, new IssueSpec(Title: "Renamed"), Ct));

        var read = Ok(await Tracker.GetIssueAsync(issue, Ct));
        Assert.Equal(("Renamed", "The body."), (read.Title, read.Body));
        Assert.Contains(Unique, read.Labels);
    }

    [Fact]
    public async Task A_transition_moves_to_a_library_status_and_repeating_it_succeeds()
    {
        var issue = Ok(await CreateAsync("transition"));
        var (first, second) = Statuses;

        Ok(await Tracker.TransitionAsync(issue, first, Ct));
        Assert.Equal(first, Ok(await Tracker.GetIssueAsync(issue, Ct)).Status);

        Ok(await Tracker.TransitionAsync(issue, second, Ct));
        Ok(await Tracker.TransitionAsync(issue, second, Ct));
        Assert.Equal(second, Ok(await Tracker.GetIssueAsync(issue, Ct)).Status);
    }

    [Fact]
    public async Task Linking_twice_succeeds()
    {
        var from = Ok(await CreateAsync("link-from"));
        var to = Ok(await CreateAsync("link-to"));

        Ok(await Tracker.LinkAsync(from, to, "relates", Ct));
        Ok(await Tracker.LinkAsync(from, to, "relates", Ct));
    }

    [Fact]
    public async Task Commenting_twice_with_one_key_adds_one_comment()
    {
        var issue = Ok(await CreateAsync("comment"));

        var first = Ok(await Tracker.CommentAsync(issue, "Started.", $"{Unique}-c1", Ct));
        var second = Ok(await Tracker.CommentAsync(issue, "Started.", $"{Unique}-c1", Ct));
        Ok(await Tracker.CommentAsync(issue, "Done.", $"{Unique}-c2", Ct));

        Assert.Equal(first, second);
        var comments = await CommentsAsync(issue);
        Assert.Equal(2, comments.Count);
        Assert.Single(comments, c => c.Contains("Started.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Search_finds_by_label_parent_and_marker()
    {
        var parent = Ok(await CreateAsync("search-parent"));
        var child = Ok(await CreateAsync("search-child", "Child", parent));

        Assert.Equal(2, (await SearchAsync(new IssueQuery(Label: Unique), 2)).Count);
        Assert.Equal([child], await SearchAsync(new IssueQuery(Parent: parent), 1));
        Assert.Equal([parent], await SearchAsync(new IssueQuery(Marker: $"{Unique}-search-parent"), 1));
        Assert.Empty(Ok(await Tracker.SearchAsync(new IssueQuery(Label: Unique + "-none"), Ct)));
    }
}
