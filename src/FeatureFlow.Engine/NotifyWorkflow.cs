using Microsoft.Extensions.Logging;
using Temporalio.Exceptions;
using Temporalio.Workflows;

namespace FeatureFlow.Engine;

/// <summary>
/// Sends the notifications of one root run and its children (docs/06 section 3.10), beside them, so no run waits for the chat
/// service. <see cref="RunNotifier.StartAsync"/> starts it with a signal, or signals the one running; it sends what it was
/// given, one at a time in order, which keeps them in one thread and lets no two senders post the same message, and ends
/// when nothing is left. Temporal bounds and retries each send. One that finally fails is logged and dropped, and the next
/// is sent.
/// </summary>
[Workflow("Notify")]
public class NotifyWorkflow
{
    /// <summary>
    /// One attempt outlasts a provider call, given up after 30 s (docs/06 section 1.2). A failure is retried for ten minutes
    /// and no longer, because the messages after it wait.
    /// </summary>
    static readonly ActivityOptions Send = new()
    {
        StartToCloseTimeout = TimeSpan.FromMinutes(1),
        ScheduleToCloseTimeout = TimeSpan.FromMinutes(10),
        RetryPolicy = new() { InitialInterval = TimeSpan.FromSeconds(1), MaximumInterval = TimeSpan.FromMinutes(1) },
    };

    readonly Queue<Notice> waiting = new();

    public static string IdOf(string rootRunId) => $"notify:{rootRunId}";

    [WorkflowRun]
    public async Task RunAsync()
    {
        // The signal that started it may be handled after this method begins.
        await Workflow.WaitConditionAsync(() => waiting.Count > 0);
        while (waiting.TryDequeue(out var notice))
        {
            try
            {
                await Workflow.ExecuteActivityAsync((RunActivities a) => a.NotifyAsync(notice), Send);
            }
            catch (ActivityFailureException e)
            {
                Workflow.Logger.LogWarning("{Workflow}: {Event} was not sent, and is dropped; the run is not affected: {Reason}", Workflow.Info.WorkflowId, notice.Event,
                    (e.InnerException ?? e).Message);
            }
        }
    }

    [WorkflowSignal]
    public Task AddAsync(IReadOnlyList<Notice> notices)
    {
        foreach (var notice in notices)
            waiting.Enqueue(notice);
        return Task.CompletedTask;
    }
}
