using FeatureFlow.Providers.Abstractions;
using Temporalio.Api.Enums.V1;

namespace FeatureFlow.Integration.Tests;

/// <summary>
/// Notifications against real runs (docs/06 section 3.10): they are sent beside the run, so a chat service that hangs delays
/// no record and not the run's end; one that fails for a while gets each message once it answers; and a message it refuses
/// does not stop the next.
/// </summary>
[Trait("Category", "Integration")]
public class NotificationTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static readonly string[] Events = [NotificationEvents.DecisionNeeded, NotificationEvents.Resumed, NotificationEvents.Completed];

    /// <summary>A chat whose every post does what <paramref name="post"/> says, given the post's number from 1.</summary>
    sealed class Chat(Func<int, CancellationToken, Task<ProviderResult<MessageRef>>> post) : INotificationsProvider
    {
        int posts;

        public int Posts => Volatile.Read(ref posts);

        public ProviderDescription Describe() => new("notifications", "test_chat", "0", new NoCapabilities());

        public Task<ProviderResult<Unit>> CheckAsync(CancellationToken cancellationToken) => Task.FromResult(ProviderResult<Unit>.Success(default));

        public Task<ProviderResult<MessageRef>> SendAsync(string channel, Notification message, MessageRef? thread, CancellationToken cancellationToken) =>
            post(Interlocked.Increment(ref posts), cancellationToken);

        public Task<ProviderResult<MessageRef>> PostDecisionAsync(string channel, DecisionRequest request, MessageRef? thread, CancellationToken cancellationToken) =>
            post(Interlocked.Increment(ref posts), cancellationToken);
    }

    static Task<Harness> StartAsync(string name, Chat chat) =>
        Harness.StartAsync(name, without: ["notifications"], libraries: [Path.Combine(Harness.TestLibraries, "m7s")],
            providers: "  notifications: { instances: { test_chat: {} } }", factories: [new ProviderFactory("notifications", "test_chat", [], _ => chat)],
            organisation: "notifications: { routing: { " + string.Join(", ", Events.Select(e => e + ": { channel: \"#ff\" }")) + " }, events: [" + string.Join(", ", Events) + "] }");

    /// <summary>A run with one decision, answered: it opens a wait, closes it and completes, each a notification.</summary>
    static async Task<string> DecideAsync(Harness h)
    {
        var id = h.Start("m7s:templates/decide");
        var waitId = await h.WaitForWaitAsync(id, TimeSpan.FromSeconds(60));
        Assert.NotNull(waitId);
        var (exit, _, error) = h.Cli("answer", id, waitId, "approved");
        Assert.True(exit == 0, error);
        Assert.Equal("completed", await h.Client.GetWorkflowHandle(id).GetResultAsync<string>());
        return id;
    }

    [Fact]
    public async Task A_chat_that_never_answers_delays_neither_a_record_nor_the_runs_end()
    {
        var chat = new Chat(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("not reached");
        });
        await using var h = await StartAsync("hangs", chat);

        var id = await DecideAsync(h);

        // The run's own history says how long each record took. A record that waited for the chat would take as long as one
        // send is allowed, 30 s from the engine's provider timeouts; writing one takes milliseconds.
        var history = (await h.Client.GetWorkflowHandle(id).FetchHistoryAsync()).Events.ToList();
        var records = history.Where(e => e.EventType == EventType.ActivityTaskScheduled && e.ActivityTaskScheduledEventAttributes.ActivityType.Name == "Record").ToList();
        var slowest = records.Max(s => history.Single(e => e.ActivityTaskCompletedEventAttributes?.ScheduledEventId == s.EventId).EventTime.ToDateTimeOffset() - s.EventTime.ToDateTimeOffset());
        Assert.True(slowest < TimeSpan.FromSeconds(8), $"a record took {slowest}");
        // The chat was asked, so it could have delayed the run.
        for (var until = DateTime.UtcNow.AddSeconds(30); chat.Posts == 0; await Task.Delay(100, Ct))
            Assert.True(DateTime.UtcNow < until, "nothing was sent");
    }

    [Fact]
    public async Task A_chat_that_fails_for_a_while_gets_every_message_once_in_order_when_it_answers()
    {
        var chat = new Chat((n, _) => Task.FromResult(n <= 3
            ? ProviderResult<MessageRef>.Failure("server_error", "scripted: the chat is down")
            : ProviderResult<MessageRef>.Success(new MessageRef("#ff", $"m{n}"))));
        await using var h = await StartAsync("recovers", chat);

        var id = await DecideAsync(h);

        var sent = await SentAsync(h, id, Events.Length);
        Assert.Equal(Events, sent.Select(n => n.Event));
        Assert.Equal(3 + Events.Length, chat.Posts);
        Assert.All(sent.Skip(1), n => Assert.Equal(sent[0].Message, n.Thread));
    }

    [Fact]
    public async Task A_message_the_chat_refuses_is_dropped_and_the_next_is_sent()
    {
        var chat = new Chat((n, _) => Task.FromResult(n == 1
            ? ProviderResult<MessageRef>.Failure("validation_failed", "scripted: the chat refuses this message")
            : ProviderResult<MessageRef>.Success(new MessageRef("#ff", $"m{n}"))));
        await using var h = await StartAsync("refused", chat);

        var id = await DecideAsync(h);

        Assert.Equal(Events.Skip(1), (await SentAsync(h, id, Events.Length - 1)).Select(n => n.Event));
        Assert.Equal(Events.Length, chat.Posts);
    }

    /// <summary>The run's messages once <paramref name="count"/> are sent.</summary>
    static async Task<IReadOnlyList<NotificationRecord>> SentAsync(Harness h, string id, int count)
    {
        var records = h.Host.Providers.Required<IRecordStoreProvider>("record_store");
        for (var until = DateTime.UtcNow.AddSeconds(60); ; await Task.Delay(200, Ct))
        {
            var sent = (await records.QueryAsync<NotificationRecord>(Queries.Notifications, new Dictionary<string, string> { ["run_id"] = id }, Ct)).Unwrap();
            if (sent.Count >= count)
                return sent;
            Assert.True(DateTime.UtcNow < until, "sent only " + string.Join(", ", sent.Select(n => n.Event)));
        }
    }
}
