using FeatureFlow.Providers.Abstractions;
using Microsoft.Extensions.Logging;
using Temporalio.Activities;
using Temporalio.Exceptions;
using static FeatureFlow.Engine.Agent.AgentStep;

namespace FeatureFlow.Engine.Agent;

/// <summary>
/// The agent worker's settings: the URLs at which sandboxes reach its replicas (any replica serves any step),
/// the model proxy's base URL as sandboxes see it, how often commits are detected, the sandbox client
/// executable copied into each sandbox, how often a session's progress is read, and how often the activity
/// read is recorded (<see cref="StepSession.DefaultActivityFlush"/>).
/// </summary>
public sealed record AgentWorkerOptions(
    IReadOnlyList<string> AgentUrls,
    string ModelBaseUrl,
    TimeSpan CommitInterval,
    string? SandboxClient,
    TimeSpan? PollInterval = null,
    TimeSpan? ActivityFlush = null);

/// <summary>A work failure of the step: the attempt fails and the core counts it.</summary>
public sealed class StepWorkException(string message) : Exception(message);

/// <summary>The step cannot produce a trustworthy outcome; the run raises an intervention.</summary>
public sealed class StepCannotAnswerException(string message) : Exception(message);

/// <summary>
/// The agent step's activity on an agent worker. It is called by name, <c>RunAgentStep</c>,
/// because <c>Engine</c> may not reference this project.
/// <para>
/// Prepare: create the sandbox, or re-attach to it by the step's key; check out the work branch from the hidden
/// reference if an earlier attempt pushed there, else from the branch; create the output folder, the home
/// directory and the inputs manifest. Start the runtime with the step's token, or re-attach to its
/// session. Supervise: push new commits to the hidden reference about every
/// <see cref="AgentWorkerOptions.CommitInterval"/>. Collect: the report the engine tools recorded, else the file
/// fallback, checked against the contract with correction turns. Finish: commit leftovers, push, move the work
/// branch once, copy the artifacts out, dispose of the sandbox. It heartbeats throughout, so Temporal starts the step
/// again only when its worker is gone: any part may take longer than the heartbeat timeout, and each call in it has a
/// time limit of its own.
/// </para>
/// <para>
/// Everything a later attempt needs is in the record store, the remote, or the sandbox, never in this worker's
/// memory, so a worker killed mid-step loses nothing: Temporal retries the activity and the next worker resumes
/// from the same sandbox.
/// </para>
/// </summary>
public sealed class AgentActivities(ProviderSet providers, StepTokens tokens, AgentWorkerOptions options)
{
    public const string ActivityName = "RunAgentStep";

    /// <summary>How often a running step heartbeats. Temporal's client sends fewer: about four in five of the heartbeat timeout apart.</summary>
    static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(1);

    readonly SemaphoreSlim clientGate = new(1, 1);
    ArtifactRef? clientArtifact;

    [Activity(ActivityName)]
    public async Task<StepOutcome> RunAgentStepAsync(StepCall call)
    {
        var context = ActivityExecutionContext.Current;
        await using var heartbeat = new Timer(_ => context.Heartbeat(), null, TimeSpan.Zero, HeartbeatInterval);
        // The step's role picks the runtime instance, else the run's default; in a dry run the dry_run instance stands in, so a
        // mapped role never acts through a real runtime. Its name, as resolved, names the step's hook reading and model proxy in its token.
        var instance = providers.NameForRun("agent_runtime", call.Agent?.Mapping?.AgentRuntime, call.DryRun);
        var runtime = (instance is null ? null : providers.Instance("agent_runtime", instance)) as IAgentRuntimeProvider;
        if (runtime is null)
            return new StepOutcome(StepOutcome.CannotAnswer, null, call.Agent?.Mapping?.AgentRuntime is { } mapped && !call.DryRun
                ? $"role_mapping names the agent runtime '{mapped}', which this agent worker does not configure"
                : $"an agent step needs an agent runtime{(call.DryRun ? " for a dry run" : "")}, and one is not configured");
        if (providers.ForRun("sandbox", call.DryRun) is not ISandboxProvider sandboxes || providers.ForRun("vcs", call.DryRun) is not IVcsProvider vcs)
            return new StepOutcome(StepOutcome.CannotAnswer, null,
                $"an agent step needs a sandbox and a vcs provider{(call.DryRun ? " for a dry run" : "")}, and one is not configured");
        try
        {
            return await ExecuteAsync(new AgentStep(call, providers, sandboxes, vcs, context), instance!, runtime);
        }
        catch (StepWorkException e)
        {
            return new StepOutcome(StepOutcome.WorkFailed, null, e.Message);
        }
        catch (StepCannotAnswerException e)
        {
            return new StepOutcome(StepOutcome.CannotAnswer, null, e.Message);
        }
    }

    /// <summary>The sandbox client, put in the artifact store once per worker, then copied into each sandbox.</summary>
    async Task<ArtifactRef> ClientAsync(CancellationToken ct)
    {
        await clientGate.WaitAsync(ct);
        try
        {
            if (clientArtifact is not null)
                return clientArtifact;
            if (options.SandboxClient is not { } path || !File.Exists(path))
                throw new ApplicationFailureException(
                    $"the sandbox client {options.SandboxClient} does not exist: publish FeatureFlow.SandboxClient for the sandbox's OS",
                    errorType: "infrastructure");
            await using var stream = File.OpenRead(path);
            return clientArtifact = Must(await providers.Required<IArtifactStoreProvider>("artifact_store").PutAsync(stream, ct));
        }
        finally
        {
            clientGate.Release();
        }
    }

    /// <summary>One attempt at the step: its workspace, then its session until a report is collected, then publishing.</summary>
    async Task<StepOutcome> ExecuteAsync(AgentStep step, string instance, IAgentRuntimeProvider runtime)
    {
        var (call, settings) = (step.Call, step.Settings);
        await RecordStepAsync(step, revoked: false);
        var token = tokens.Issue(new StepClaims(step.Key, call.Step.RunId, step.Spec.WorkflowId, call.Step.StepId, settings.WriteAccess, settings.Tools,
            DateTimeOffset.UtcNow.Add((call.Timeout ?? AgentLimits.DefaultTimeout) + settings.Limits.QuestionsTimeout * settings.Limits.QuestionsMax
                + TimeSpan.FromHours(2)).ToUnixTimeSeconds(),
            instance));
        var task = new AgentTask(call.Step, call.What, null, call.Inputs, call.Contract)
        {
            Tools = settings.Tools,
            WriteAccess = settings.WriteAccess,
            Engine = new EngineEndpoints(options.AgentUrls, options.ModelBaseUrl, token),
            Paths = step.Paths,
            Questions = settings.Limits.QuestionsMax > 0,
            Model = step.Spec.Mapping?.Model,
            Planning = settings.Planning,
        };

        var workspace = new StepWorkspace(step, ClientAsync);
        try
        {
            var checkout = await workspace.PrepareAsync();
            var collected = await CollectAsync(new StepSession(step, task, runtime, options, checkout, workspace.PushCommitsAsync),
                new StepCollection(step, checkout.Copy.Sandbox));
            var outcome = await new StepPublishing(step, checkout, workspace.PushCommitsAsync).PublishAsync(collected);
            await EndAsync(step, workspace.CloseAsync);
            return outcome;
        }
        catch (OperationCanceledException) when (step.Token.IsCancellationRequested
                                                 && step.Context.CancelReason is ActivityCancelReason.CancelRequested or ActivityCancelReason.GoneFromServer)
        {
            // The step was cancelled (a decided join, an abort): stop the agent, keep its commits on the hidden
            // reference for a later attempt, and remove the sandbox. The workflow waits for this to finish.
            // A worker shutting down is not a cancellation of the step: the sandbox is left for the next worker.
            // A run that has gone (it ended without waiting) will not resume the step either.
            await EndAsync(step, () => workspace.CancelAsync(sandbox => StepSession.StopAsync(step, task, runtime, sandbox)));
            throw;
        }
        catch (Exception e) when (e is StepWorkException or StepCannotAnswerException)
        {
            // The attempt has ended: its commits stay on the hidden reference, its sandbox goes, its token is revoked.
            await EndAsync(step, () => workspace.Sandbox is null ? Task.CompletedTask : workspace.KeepCommitsAndDisposeAsync());
            throw;
        }
    }

    /// <summary>
    /// Ends the attempt: releases its sandbox and revokes the step's token. A step's attempts share both, so an attempt
    /// that a newer one has superseded leaves them to it. It is looked at again after the release, which takes a while.
    /// </summary>
    static async Task EndAsync(AgentStep step, Func<Task> release)
    {
        if (!await step.IsSupersededAsync())
            await release();
        if (!await step.IsSupersededAsync())
            await RecordStepAsync(step, revoked: true);
        else
            step.Context.Logger.LogInformation("An attempt of {Step} ended after a newer one took over; the sandbox and token are left to that one", step.Key);
    }

    /// <summary>Runs the session until it leaves a report the engine takes, continuing it with each correction.</summary>
    static async Task<CollectedReport> CollectAsync(StepSession session, StepCollection collection)
    {
        await session.OpenAsync();
        while (true)
        {
            var (collected, correction) = await collection.CollectAsync(await session.RunAsync());
            if (collected is not null)
                return collected;
            session.Continue(correction);
        }
    }

    /// <summary>Records the attempt as the step's latest. A step's token stops working when its attempt ends (the endpoint refuses a revoked step).</summary>
    static Task RecordStepAsync(AgentStep step, bool revoked) => step.RecordAsync(new RecordBatch(AgentSteps:
    [
        new AgentStepRecord(step.Key, step.Call.Step.RunId, step.Spec.WorkflowId, step.Call.Step.StepId, step.Settings.Level, step.Call.Contract,
            step.Settings.Limits, DateTimeOffset.UtcNow, revoked, step.Attempt),
    ]));
}
