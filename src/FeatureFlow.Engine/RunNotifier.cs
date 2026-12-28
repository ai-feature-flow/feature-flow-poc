using FeatureFlow.Interpreter;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;
using Temporalio.Client;
using Temporalio.Exceptions;

namespace FeatureFlow.Engine;

/// <summary>
/// One message to send: its event (<see cref="NotificationEvents"/>) and the record it tells of, which is an opened or closed
/// wait, a wait's reminder on the timeline, or an ended run.
/// </summary>
public sealed record Notice(string Event, WaitRecord? Wait = null, TimelineRecord? Reminded = null, RunRecord? Ended = null);

/// <summary>
/// Sends a run's notifications (docs/06 section 3.10) from what the run records, never from the run's workflow: an opened
/// wait is <c>decision_needed</c> with its kind and choices, a reminder the run traced on a wait still open
/// <c>reminder</c>, a closed one <c>resumed</c>, an ended run <c>completed</c> or <c>failed</c>. Stuck-run detection's waits
/// are <c>stalled</c> or <c>stuck</c> (<see cref="StuckRuns"/>). Whoever wrote the records calls <see cref="StartAsync"/>,
/// which hands their notices to the root run's <see cref="NotifyWorkflow"/> and does not wait for the chat; that workflow
/// sends each with <see cref="SendAsync"/>, in its own activity. Organisation configuration filters which events are sent
/// at all and routes each to a channel (<c>notifications.events</c>, <c>notifications.routing</c>, docs/07 section 3).
/// Each message is sent once per <see cref="NotificationEvents.Key"/>, kept as a <see cref="NotificationRecord"/> (LOG
/// 201), so a retry or a restart does not repeat it. All messages of a root run and its children in one channel go in one
/// thread, started by the first of them.
/// </summary>
public sealed class RunNotifier(EngineServices services)
{
    /// <summary>The <see cref="NotificationRecord.Event"/> of a thread started on a root run's behalf by one of its children.</summary>
    public const string ThreadEvent = "thread";

    /// <summary>The choices a chat button can answer alone: an intervention's other recoveries need a step, a count or a status.</summary>
    static readonly HashSet<string> InterventionButtons = ["retry"];

    IRecordStoreProvider Records => services.RecordStore;

    INotificationsProvider? Provider => services.Providers.ForRun("notifications", false) as INotificationsProvider;

    /// <summary>
    /// Hands what <paramref name="batch"/>, already recorded, has to tell to its root run's <see cref="NotifyWorkflow"/>,
    /// starting it if it is not running. Does nothing when nothing is to be sent.
    /// </summary>
    public async Task StartAsync(ITemporalClient? client, RecordBatch batch, CancellationToken ct)
    {
        foreach (var run in NoticesOf(batch).GroupBy(RunOf))
        {
            var temporal = client ?? throw new InvalidOperationException("notifications need a Temporal client");
            var options = new WorkflowOptions(NotifyWorkflow.IdOf(await RootOfAsync(run.Key, ct)), services.Installation.TaskQueue) { Rpc = new() { CancellationToken = ct } };
            options.SignalWithStart((NotifyWorkflow w) => w.AddAsync(run.ToList()));
            await temporal.StartWorkflowAsync((NotifyWorkflow w) => w.RunAsync(), options);
        }
    }

    /// <summary>The notices of a batch the organisation wants sent, in the order they are sent: waits, reminders, ended runs.</summary>
    public IReadOnlyList<Notice> NoticesOf(RecordBatch batch)
    {
        if (Provider is null)
            return [];
        // Stuck-run detection's waits (StuckRuns) are the event of their kind.
        var waits = (batch.Waits ?? []).Select(w => new Notice(
            !w.Open ? NotificationEvents.Resumed : w.Kind is NotificationEvents.Stalled or NotificationEvents.Stuck ? w.Kind : NotificationEvents.DecisionNeeded, Wait: w));
        var reminders = (batch.Timeline ?? []).Where(t => t.Kind == Reminded).Select(t => new Notice(NotificationEvents.Reminder, Reminded: t));
        var ended = (batch.Runs ?? []).Where(r => r.Status is not ("starting" or "running"))
            .Select(r => new Notice(r.Status == "completed" ? NotificationEvents.Completed : NotificationEvents.Failed, Ended: r));
        return waits.Concat(reminders).Concat(ended).Where(n => services.Organisation.Notifications.Events.Contains(n.Event)).ToList();
    }

    static string RunOf(Notice notice) => notice.Wait?.RunId ?? notice.Reminded?.RunId ?? notice.Ended!.RunId;

    /// <summary>A notice as it is sent: its key, and either a notification or a decision request.</summary>
    sealed record Pending(string Key, string RunId, string? StepId, Notification? Message, DecisionRequest? Decision);

    /// <summary>The message of a notice, or null for a reminder of a wait that has closed.</summary>
    async Task<Pending?> PendingAsync(Notice notice, CancellationToken ct)
    {
        if (notice.Ended is { } run)
        {
            var about = $"{run.Template}, requested by {run.Requester}" + (run.Repositories.Count == 0 ? "" : $", on {string.Join(", ", run.Repositories)}")
                       + (run.Detail is { Length: > 0 } detail ? $"\n{detail}" : "");
            return new Pending(NotificationEvents.Key(run.RunId, null, 0, notice.Event), run.RunId, null,
                new Notification(notice.Event, run.RunId, $"Run {run.RunId} {run.Status}", about), null);
        }

        // A reminder the run traced (docs/04 section 4): the decision request again, numbered, while its wait is still open.
        if (notice.Reminded is { } t)
        {
            var number = int.Parse(t.Detail!, System.Globalization.CultureInfo.InvariantCulture);
            return await StoredWaitAsync(t.RunId, t.StepId, ct) is { Open: true } open
                ? new Pending(NotificationEvents.Key(open.RunId, open.WaitId, number, notice.Event), open.RunId, open.StepId, null, DecisionOf(open, number))
                : null;
        }

        var wait = notice.Wait!;
        var key = NotificationEvents.Key(wait.RunId, wait.WaitId, 0, notice.Event);
        // A stalled or stuck run is a message rather than a decision to answer.
        if (notice.Event is NotificationEvents.Stalled or NotificationEvents.Stuck)
            return new Pending(key, wait.RunId, null, new Notification(notice.Event, wait.RunId, $"Run {wait.RunId} is {wait.Kind}", wait.Prompt), null);
        if (wait.Open)
            return new Pending(key, wait.RunId, wait.StepId, null, DecisionOf(wait, 0));

        // A closing record keeps only the wait's id: what it was is in the opening record, and who answered in the timeline.
        var opened = await StoredWaitAsync(wait.RunId, wait.WaitId, ct);
        var answer = await AnswerOfAsync(wait, ct);
        var what = opened is null ? $"wait {wait.WaitId}" : $"{opened.Kind} {wait.WaitId} ({opened.DecisionType}) at {opened.StepId}";
        var text = opened?.Kind is NotificationEvents.Stalled or NotificationEvents.Stuck
            ? $"no longer {opened.Kind}: the run has moved or ended"
            : answer is null ? $"{what} closed without an answer from a person" : $"{what} was answered: {answer}";
        return new Pending(key, wait.RunId, opened?.StepId, new Notification(notice.Event, wait.RunId, $"Run {wait.RunId} resumed", text, opened?.StepId), null);
    }

    /// <summary>The timeline entry the core writes on a wait as it reminds it, with the reminder's number.</summary>
    const string Reminded = "reminded";

    /// <summary>A wait as the store holds it, with what its opening record said.</summary>
    async Task<WaitRecord?> StoredWaitAsync(string runId, string waitId, CancellationToken ct) =>
        (await Records.QueryAsync<WaitRecord>(Queries.Waits, new Dictionary<string, string> { ["run_id"] = runId }, ct)).Unwrap()
        .FirstOrDefault(w => w.WaitId == waitId && w.Kind.Length > 0);

    /// <summary>
    /// A wait as a decision request: <paramref name="reminder"/> 0 for the first, else the reminder's number. Merging anyway
    /// needs a person's reason, which a button cannot carry, so it is not offered as one.
    /// </summary>
    static DecisionRequest DecisionOf(WaitRecord wait, int reminder)
    {
        var choices = wait.Kind == "intervention" ? wait.Choices.Where(InterventionButtons.Contains).ToList() : wait.Choices.Where(c => c != ActionDecisions.MergeAnyway).ToList();
        return new DecisionRequest(wait.RunId, wait.WaitId, wait.Kind, wait.DecisionType, wait.Prompt, choices, wait.StepId, Reminder: reminder);
    }

    /// <summary>
    /// The answer as the run applied it, from its own timeline (<c>answered</c>: "approved by alice"; for an agent's
    /// question, <c>question_answered</c>), recorded with the closed wait or before it. The API's answer records are not
    /// used: the run may record the closed wait before the API records the delivery.
    /// </summary>
    async Task<string?> AnswerOfAsync(WaitRecord closed, CancellationToken ct) =>
        (await Records.QueryAsync<TimelineRecord>(Queries.Timeline, new Dictionary<string, string> { ["run_id"] = closed.RunId, ["after"] = "0" }, ct)).Unwrap()
        .Select(t => t.Kind switch
        {
            "answered" when t.StepId == closed.WaitId => t.Detail,
            "question_answered" when t.Detail?.StartsWith(closed.WaitId + " by ", StringComparison.Ordinal) == true => t.Detail[(closed.WaitId.Length + 1)..],
            _ => null,
        }).LastOrDefault(a => a is not null);

    /// <summary>
    /// Sends one notice unless it was sent before, and records it. A send that fails throws, for Temporal to retry; one a
    /// retry cannot help (the chat refused it, or its event has no route) throws as not retryable.
    /// </summary>
    public async Task SendAsync(Notice notice, CancellationToken ct)
    {
        if (Provider is not { } provider || await PendingAsync(notice, ct) is not { } item)
            return;
        if (services.Organisation.Notifications.Routing.GetValueOrDefault(notice.Event)?.Channel is not { Length: > 0 } channel)
            throw new ApplicationFailureException($"{item.Key}: {notice.Event} has no route in notifications.routing", errorType: "notification", nonRetryable: true);

        if ((await Records.QueryAsync<NotificationRecord>(Queries.Notification, new Dictionary<string, string> { ["key"] = item.Key }, ct)).Unwrap().Count > 0)
            return;
        var root = await RootOfAsync(item.RunId, ct);
        var thread = await ThreadAsync(root, channel, ct);
        var sent = item.Decision is { } decision
            ? await provider.PostDecisionAsync(channel, decision, thread, ct)
            : await provider.SendAsync(channel, item.Message!, thread, ct);
        if (sent.Error is { } error)
            throw new ApplicationFailureException($"{item.Key} to {channel}: {error.Reason}: {error.Message}", errorType: "notification",
                nonRetryable: error.Class == ProviderErrorClass.Work, nextRetryDelay: error.RetryAfter);

        var now = DateTimeOffset.UtcNow;
        var records = new List<NotificationRecord> { new(item.Key, item.RunId, item.StepId, notice.Event, sent.Value!, thread, now) };
        // A child's message that starts the thread starts it for the root run, so the root and its other children reply in it.
        if (thread is null && root != item.RunId)
            records.Add(new NotificationRecord(NotificationEvents.Key(root, null, 0, $"{ThreadEvent}:{channel}"), root, null, ThreadEvent, sent.Value!, null, now));
        (await Records.AppendAsync(new RecordBatch(Notifications: records), ct)).Unwrap();
    }

    /// <summary>The thread a root run's messages in <paramref name="channel"/> reply in: the first top-level message recorded for it there.</summary>
    async Task<MessageRef?> ThreadAsync(string root, string channel, CancellationToken ct) =>
        (await Records.QueryAsync<NotificationRecord>(Queries.Notifications, new Dictionary<string, string> { ["run_id"] = root }, ct)).Unwrap()
        .FirstOrDefault(n => n.Thread is null && n.Message.Channel == channel)?.Message;

    /// <summary>The root of a run's tree, by its records' parents.</summary>
    async Task<string> RootOfAsync(string runId, CancellationToken ct)
    {
        var id = runId;
        for (var depth = 0; depth < 32; depth++)
        {
            var run = (await Records.QueryAsync<RunRecord>(Queries.Run, new Dictionary<string, string> { ["run_id"] = id }, ct)).Unwrap().FirstOrDefault();
            if (run?.ParentRunId is not { Length: > 0 } parent)
                return id;
            id = parent;
        }

        return id;
    }
}
