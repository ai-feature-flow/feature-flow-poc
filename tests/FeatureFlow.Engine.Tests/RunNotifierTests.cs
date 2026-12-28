using FeatureFlow.Interpreter;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Local;
using FeatureFlow.Providers.Testing;
using Temporalio.Exceptions;

namespace FeatureFlow.Engine.Tests;

/// <summary>
/// The engine's notifications (docs/06 section 3.10): what the run records becomes messages, routed and filtered by
/// organisation configuration, once per run, step, attempt and event, in one thread per root run per channel, and a
/// failed send fails its own activity, for Temporal to retry where that can help.
/// </summary>
public sealed class RunNotifierTests : IDisposable
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    readonly string folder = Path.Combine(Path.GetTempPath(), "ff-notify-" + Guid.NewGuid().ToString("N"));
    readonly SqliteRecordStore records;
    readonly InMemoryNotifications chat = new InMemoryNotifications().AddChannel("#decisions").AddChannel("#runs");
    readonly DateTimeOffset now = DateTimeOffset.UtcNow;

    public RunNotifierTests()
    {
        Directory.CreateDirectory(folder);
        records = new SqliteRecordStore(Path.Combine(folder, "records.db"));
    }

    public void Dispose() => Directory.Delete(folder, recursive: true);

    static readonly NotificationsConfig Routed = new(new Dictionary<string, NotificationRoute>
    {
        [NotificationEvents.DecisionNeeded] = new("#decisions"),
        [NotificationEvents.Resumed] = new("#decisions"),
        [NotificationEvents.Completed] = new("#runs"),
        [NotificationEvents.Failed] = new("#runs"),
    }, [NotificationEvents.DecisionNeeded, NotificationEvents.Resumed, NotificationEvents.Completed, NotificationEvents.Failed]);

    EngineServices Services(NotificationsConfig? config = null, IProvider? provider = null)
    {
        var providers = new ProviderSet(
            new Dictionary<string, IReadOnlyDictionary<string, IProvider>>
            {
                ["record_store"] = new Dictionary<string, IProvider> { ["sqlite"] = records },
                ["notifications"] = new Dictionary<string, IProvider> { ["chat"] = provider ?? chat },
            },
            new Dictionary<string, string> { ["record_store"] = "sqlite", ["notifications"] = "chat" },
            new Dictionary<string, string>());
        var installation = new InstallationConfig("localhost:7233", "default", "q", 5120, new Dictionary<string, ProviderTypeConfig>(),
            new ApiAuthConfig("local_token", null, "someone", []), 3, 10, Path.Combine(folder, "installation.yaml"));
        var organisation = new OrganisationConfig("t", [], new PolicyConfig([], null, null, null, null), Path.Combine(folder, "organisation.yaml"))
        {
            Notifications = config ?? Routed,
        };
        return new EngineServices(providers, installation, organisation);
    }

    RunRecord Run(string id, string status, string? parent = null) => new(id, parent, "std:templates/ticket_delivery", status, "pat", ["acme/api"], false, now, null);

    WaitRecord Wait(string run, string id, string kind = "gate", bool open = true, IReadOnlyList<string>? choices = null) =>
        open
            ? new WaitRecord(run, id, kind, "approve_spec", "ticket.spec_approval", "Approve the spec?", choices ?? ["approved", "rejected"], true, now)
            : new WaitRecord(run, id, "", "", "", "", [], false, now);

    /// <summary>What the run's record activity does: append, then notify. Returns the workflows the notices were handed to.</summary>
    async Task<List<string>> RecordAsync(EngineServices services, RecordBatch batch)
    {
        (await records.AppendAsync(batch, Ct)).Unwrap();
        return await NotifyAsync(services, batch);
    }

    static async Task<List<string>> NotifyAsync(EngineServices services, RecordBatch batch)
    {
        var temporal = new NotifyingTemporal(services);
        await new RunNotifier(services).StartAsync(temporal.Client, batch, Ct);
        return temporal.WorkflowIds;
    }

    [Fact]
    public async Task Each_event_goes_to_its_routed_channel_and_an_event_not_listed_or_not_routed_is_not_sent()
    {
        await RecordAsync(Services(), new RecordBatch([Run("r1", "running")], [Wait("r1", "gate-1")]));
        await RecordAsync(Services(), new RecordBatch([Run("r1", "completed")]));

        var decision = Assert.Single(chat.Messages("#decisions")).Decision!;
        Assert.Equal(("r1", "gate-1", "gate", "ticket.spec_approval"), (decision.RunId, decision.WaitId, decision.Kind, decision.DecisionType));
        Assert.Equal(["approved", "rejected"], decision.Choices);
        Assert.Contains("[completed] Run r1 completed", Assert.Single(chat.Messages("#runs")).Text);

        // Filtered: failed is routed but not listed in events. Unrouted: decision_needed listed with no channel.
        var filtered = new NotificationsConfig(Routed.Routing, [NotificationEvents.Completed]);
        await RecordAsync(Services(filtered), new RecordBatch([Run("r2", "failed")], [Wait("r2", "gate-1")]));
        var unrouted = new NotificationsConfig(new Dictionary<string, NotificationRoute>(), [NotificationEvents.DecisionNeeded]);
        var failed = await Assert.ThrowsAsync<ApplicationFailureException>(() => RecordAsync(Services(unrouted), new RecordBatch(Waits: [Wait("r3", "gate-1")])));
        Assert.True(failed.NonRetryable);
        Assert.Contains("decision_needed has no route in notifications.routing", failed.Message);

        Assert.DoesNotContain(AllMessages(), m => m.Text.Contains("r2", StringComparison.Ordinal) || m.Text.Contains("r3", StringComparison.Ordinal));
        Assert.Empty(await NotificationsOf("r2"));
    }

    [Fact]
    public async Task A_batch_recorded_again_after_a_restart_sends_nothing_again()
    {
        var batch = new RecordBatch([Run("r1", "failed")], [Wait("r1", "intervention-2", "intervention", choices: ["retry", "go_to", "end"])]);
        await RecordAsync(Services(), batch);

        // A new notifier is a restarted worker; the records are the only memory of what was sent.
        await NotifyAsync(Services(), batch);

        Assert.Single(AllMessages(), m => m.Decision is not null);
        Assert.Single(AllMessages(), m => m.Text.Contains("Run r1 failed", StringComparison.Ordinal));
        // An intervention offers as buttons only what needs no further input.
        Assert.Equal(["retry"], AllMessages().Single(m => m.Decision is not null).Decision!.Choices);
    }

    [Fact]
    public async Task Merging_anyway_is_not_a_button_since_a_button_carries_no_reason()
    {
        await RecordAsync(Services(), new RecordBatch(Waits: [Wait("r1", "gate-1", choices: ActionDecisions.WithoutEvidence)]));

        Assert.Equal([ActionDecisions.CheckAgain, ActionDecisions.Reject], Assert.Single(chat.Messages("#decisions")).Decision!.Choices);
    }

    [Fact]
    public async Task A_root_run_and_its_children_post_in_one_thread_per_channel_whoever_posts_first()
    {
        // The child posts first in #decisions: its message starts the root's thread there.
        await RecordAsync(Services(), new RecordBatch([Run("root", "running"), Run("root.child.1", "running", "root")]));
        await RecordAsync(Services(), new RecordBatch(Waits: [Wait("root.child.1", "gate-1")]));
        await RecordAsync(Services(), new RecordBatch(Waits: [Wait("root", "gate-1")]));
        await RecordAsync(Services(), new RecordBatch(Waits: [Wait("root.child.1", "gate-2")]));
        // The root posts first in #runs.
        await RecordAsync(Services(), new RecordBatch([Run("root", "completed")]));
        await RecordAsync(Services(), new RecordBatch([Run("root.child.1", "completed", "root")]));

        var top = Assert.Single(chat.Messages("#decisions"));
        Assert.Equal(("root.child.1", "gate-1"), (top.Decision!.RunId, top.Decision.WaitId));
        Assert.Equal(["root:gate-1", "root.child.1:gate-2"], chat.Messages("#decisions", top.Ref).Select(m => $"{m.Decision!.RunId}:{m.Decision.WaitId}"));
        var runs = Assert.Single(chat.Messages("#runs"));
        Assert.Contains("Run root completed", runs.Text);
        Assert.Contains("Run root.child.1 completed", Assert.Single(chat.Messages("#runs", runs.Ref)).Text);
    }

    [Fact]
    public async Task A_closed_wait_is_resumed_naming_the_person_who_answered()
    {
        await RecordAsync(Services(), new RecordBatch([Run("r1", "running")], [Wait("r1", "gate-1")]));

        // The run records the closed wait with its own account of the answer; the API's record of it may come later.
        await RecordAsync(Services(), new RecordBatch(Waits: [Wait("r1", "gate-1", open: false)],
            Timeline: [new TimelineRecord("r1", 1, "answered", "gate-1", "approved by alice", now)]));
        // A question closed by its timeout has no answer.
        await RecordAsync(Services(), new RecordBatch(Waits: [Wait("r1", "q-7", "question"), Wait("r1", "q-7", open: false)]));

        var thread = chat.Messages("#decisions").Single().Ref;
        var replies = chat.Messages("#decisions", thread);
        Assert.Contains("gate gate-1 (ticket.spec_approval) at approve_spec was answered: approved by alice", replies[0].Text);
        Assert.Contains("q-7", replies[^1].Text);
        Assert.Contains("closed without an answer from a person", replies[^1].Text);
    }

    sealed class Broken(Func<Task<ProviderResult<MessageRef>>> send) : INotificationsProvider
    {
        public ProviderDescription Describe() => new("notifications", "broken", "0", new NoCapabilities());

        public Task<ProviderResult<Unit>> CheckAsync(CancellationToken cancellationToken) => Task.FromResult(ProviderResult<Unit>.Success(default));

        public Task<ProviderResult<MessageRef>> SendAsync(string channel, Notification message, MessageRef? thread, CancellationToken cancellationToken) => send();

        public Task<ProviderResult<MessageRef>> PostDecisionAsync(string channel, DecisionRequest request, MessageRef? thread, CancellationToken cancellationToken) => send();
    }

    [Fact]
    public async Task A_failed_send_is_retried_only_where_that_can_help_and_records_nothing()
    {
        var batch = new RecordBatch([Run("r1", "failed")]);
        (await records.AppendAsync(batch, Ct)).Unwrap();
        async Task<ApplicationFailureException> FailAsync(ProviderError error) => await Assert.ThrowsAsync<ApplicationFailureException>(() =>
            NotifyAsync(Services(provider: new Broken(() => Task.FromResult(new ProviderResult<MessageRef>(null, error)))), batch));

        var limited = await FailAsync(new ProviderError("rate_limited", "slow down", TimeSpan.FromSeconds(7)));
        var missing = await FailAsync(new ProviderError("not_found", "no such channel"));

        Assert.Equal((false, TimeSpan.FromSeconds(7)), (limited.NonRetryable, limited.NextRetryDelay));
        Assert.True(missing.NonRetryable);
        Assert.Contains("r1||0|failed to #runs: not_found: no such channel", missing.Message);
        Assert.Empty(await NotificationsOf("r1"));

        // Not recorded, so the retry sends it.
        await NotifyAsync(Services(), batch);
        Assert.Single(AllMessages());
    }

    [Fact]
    public async Task A_run_and_its_children_are_told_of_by_one_workflow_and_nothing_to_send_starts_none()
    {
        Assert.Empty(await RecordAsync(Services(), new RecordBatch([Run("root", "running"), Run("root.child.1", "running", "root")])));

        Assert.Equal(["notify:root"], await RecordAsync(Services(), new RecordBatch(Waits: [Wait("root", "gate-1")])));
        Assert.Equal(["notify:root"], await RecordAsync(Services(), new RecordBatch(Waits: [Wait("root.child.1", "gate-1")])));
    }

    [Fact]
    public async Task With_no_notifications_provider_that_can_send_nothing_is_sent_and_nothing_fails()
    {
        await NotifyAsync(Services(provider: new DescribedOnlyProvider("notifications")), new RecordBatch([Run("r1", "failed")]));

        Assert.Empty(await NotificationsOf("r1"));
    }

    [Fact]
    public async Task A_stalled_or_stuck_wait_is_its_event_as_a_message_and_its_closing_is_resumed()
    {
        var config = new NotificationsConfig(new Dictionary<string, NotificationRoute>
        {
            [NotificationEvents.Stalled] = new("#runs"),
            [NotificationEvents.Stuck] = new("#runs"),
            [NotificationEvents.Resumed] = new("#runs"),
        }, [NotificationEvents.Stalled, NotificationEvents.Stuck, NotificationEvents.Resumed]);
        WaitRecord Of(string kind, string id) => new("r1", id, kind, "", kind, $"why it is {kind}", [], true, now);

        await RecordAsync(Services(config), new RecordBatch(Waits: [Of(NotificationEvents.Stalled, "stalled-4")]));
        await RecordAsync(Services(config), new RecordBatch(Waits: [Of(NotificationEvents.Stalled, "stalled-4") with { Open = false }, Of(NotificationEvents.Stuck, "stuck-4")]));

        var messages = AllMessages();
        Assert.All(messages, m => Assert.Null(m.Decision));
        Assert.Equal(["[stalled] Run r1 is stalled\nwhy it is stalled", "[resumed] Run r1 resumed\nno longer stalled: the run has moved or ended", "[stuck] Run r1 is stuck\nwhy it is stuck"],
            messages.Select(m => m.Text));
        Assert.Equal([NotificationEvents.Stalled, NotificationEvents.Resumed, NotificationEvents.Stuck], (await NotificationsOf("r1")).Select(n => n.Event));
    }

    List<PostedMessage> AllMessages() =>
        new[] { "#decisions", "#runs" }.SelectMany(c => chat.Messages(c).SelectMany(m => chat.Messages(c, m.Ref).Prepend(m))).ToList();

    [Fact]
    public async Task A_reminder_the_run_traced_is_sent_once_while_its_wait_is_open()
    {
        var config = new NotificationsConfig(new Dictionary<string, NotificationRoute>
        {
            [NotificationEvents.DecisionNeeded] = new("#decisions"),
            [NotificationEvents.Reminder] = new("#decisions"),
        }, [NotificationEvents.DecisionNeeded, NotificationEvents.Reminder]);
        TimelineRecord Reminded(string wait, int n) => new("r1", n, "reminded", wait, n.ToString(System.Globalization.CultureInfo.InvariantCulture), now);
        await RecordAsync(Services(config), new RecordBatch([Run("r1", "running")], [Wait("r1", "gate-1"), Wait("r1", "gate-2")]));

        var batch = new RecordBatch(Timeline: [Reminded("gate-1", 1)]);
        await RecordAsync(Services(config), batch);
        // The same batch again (a retried record activity, or a restarted worker) sends nothing more.
        await NotifyAsync(Services(config), batch);
        // A wait closed in the same batch, or before, is not reminded.
        await RecordAsync(Services(config), new RecordBatch(Waits: [Wait("r1", "gate-2", open: false)], Timeline: [Reminded("gate-2", 1)]));
        await RecordAsync(Services(config), new RecordBatch(Timeline: [Reminded("gate-2", 2)]));

        var reminders = AllMessages().Where(m => m.Decision is { Reminder: > 0 }).Select(m => m.Decision!).ToList();
        var reminder = Assert.Single(reminders);
        Assert.Equal(("gate-1", 1, "ticket.spec_approval"), (reminder.WaitId, reminder.Reminder, reminder.DecisionType));
        Assert.Equal(["approved", "rejected"], reminder.Choices);
        Assert.Single(await NotificationsOf("r1"), n => n.Event == NotificationEvents.Reminder);
    }

    async Task<IReadOnlyList<NotificationRecord>> NotificationsOf(string run) =>
        (await records.QueryAsync<NotificationRecord>(Queries.Notifications, new Dictionary<string, string> { ["run_id"] = run }, Ct)).Unwrap();
}
