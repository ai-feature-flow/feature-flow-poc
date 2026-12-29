using System.Text;
using System.Text.Json;
using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Providers.Abstractions;
using Microsoft.Extensions.Logging;
using Temporalio.Activities;
using Temporalio.Exceptions;
using static FeatureFlow.Engine.Agent.AgentActivities;

namespace FeatureFlow.Engine.Agent;

/// <summary>
/// The agent worker's settings: the URLs at which sandboxes reach its replicas (any replica serves any step,
/// RW17), the model proxy's base URL as sandboxes see it, how often commits are detected, the sandbox client
/// executable copied into each sandbox (LOG 67), how often a session's progress is read, and how often the activity
/// read is recorded (<see cref="AgentActivities.DefaultActivityFlush"/>).
/// </summary>
public sealed record AgentWorkerOptions(
    IReadOnlyList<string> AgentUrls,
    string ModelBaseUrl,
    TimeSpan CommitInterval,
    string? SandboxClient,
    TimeSpan? PollInterval = null,
    TimeSpan? ActivityFlush = null);

/// <summary>A work failure of the step: the attempt fails and the core counts it (docs/01 section 4).</summary>
public sealed class StepWorkException(string message) : Exception(message);

/// <summary>The step cannot produce a trustworthy outcome; the run raises an intervention (docs/04 section 1).</summary>
public sealed class StepCannotAnswerException(string message) : Exception(message);

/// <summary>
/// The agent step's activity (docs/04 section 3.1) on an agent worker. It is called by name, <c>RunAgentStep</c>,
/// because <c>Engine</c> may not reference this project (docs/11 section 2.3).
/// <para>
/// Prepare: create the sandbox, or re-attach to it by the step's key; check out the work branch from the hidden
/// reference if an earlier attempt pushed there, else from the branch; create the output folder (DR17), the home
/// directory (DR19) and the inputs manifest. Start the runtime with the step's token, or re-attach to its
/// session. Supervise: heartbeat, and push new commits to the hidden reference about every
/// <see cref="AgentWorkerOptions.CommitInterval"/>. Collect: the report the engine tools recorded, else the file
/// fallback, checked against the contract with correction turns. Finish: commit leftovers, push, move the work
/// branch once, copy the artifacts out, dispose of the sandbox.
/// </para>
/// <para>
/// Everything a later attempt needs is in the record store, the remote, or the sandbox, never in this worker's
/// memory, so a worker killed mid-step loses nothing: Temporal retries the activity and the next worker resumes
/// from the same sandbox (docs/02 section 4.3).
/// </para>
/// </summary>
public sealed class AgentActivities(ProviderSet providers, StepTokens tokens, AgentWorkerOptions options)
{
    internal readonly StepTokens tokens = tokens;
    internal readonly AgentWorkerOptions options = options;
    public const string ActivityName = "RunAgentStep";

    /// <summary>How often a running session's activity is recorded, at most: at most one <c>step_changed</c> per running step per flush.</summary>
    public static readonly TimeSpan DefaultActivityFlush = TimeSpan.FromSeconds(2);

    /// <summary>The most activity entries recorded for a session; past it, one <c>truncated</c> entry, and the transcript holds the rest.</summary>
    public const int ActivityCap = 500;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    readonly SemaphoreSlim clientGate = new(1, 1);
    ArtifactRef? clientArtifact;

    internal ProviderSet Providers => providers;

    internal IRecordStoreProvider Records => providers.Required<IRecordStoreProvider>("record_store");

    internal IArtifactStoreProvider Store => providers.Required<IArtifactStoreProvider>("artifact_store");

    [Activity(ActivityName)]
    public async Task<StepOutcome> RunAgentStepAsync(StepCall call)
    {
        var context = ActivityExecutionContext.Current;
        // The step's role picks the runtime instance (LOG 267), else the run's default; in a dry run the dry_run instance stands in (LOG 384).
        // Its name, as resolved, names the step's hook reading and model proxy in its token (LOG 444, 446).
        var instance = providers.NameForRun("agent_runtime", call.Agent?.Mapping?.AgentRuntime, call.DryRun);
        var runtime = (instance is null ? null : providers.Instance("agent_runtime", instance)) as IAgentRuntimeProvider;
        if (runtime is null)
            return new StepOutcome(StepOutcome.CannotAnswer, null, call.Agent?.Mapping?.AgentRuntime is { } mapped && !call.DryRun
                ? $"role_mapping names the agent runtime '{mapped}', which this agent worker does not configure"
                : $"an agent step needs an agent runtime{(call.DryRun ? " for a dry run" : "")}, and one is not configured");
        if (providers.ForRun("sandbox", call.DryRun) is not ISandboxProvider sandboxes || providers.ForRun("vcs", call.DryRun) is not IVcsProvider vcs)
            return new StepOutcome(StepOutcome.CannotAnswer, null, $"an agent step needs a sandbox and a vcs provider{(call.DryRun ? " for a dry run" : "")}, and one is not configured");
        try
        {
            return await new Run(this, call, instance!, runtime, sandboxes, vcs, context).ExecuteAsync();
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
    internal async Task<ArtifactRef> ClientAsync(CancellationToken ct)
    {
        await clientGate.WaitAsync(ct);
        try
        {
            if (clientArtifact is not null)
                return clientArtifact;
            if (options.SandboxClient is not { } path || !File.Exists(path))
                throw new ApplicationFailureException($"the sandbox client {options.SandboxClient} does not exist: publish FeatureFlow.SandboxClient for the sandbox's OS",
                    errorType: "infrastructure");
            await using var stream = File.OpenRead(path);
            return clientArtifact = Must(await Store.PutAsync(stream, ct));
        }
        finally
        {
            clientGate.Release();
        }
    }

    /// <summary>A provider result's value, or its error thrown as <see cref="ProviderError.ForStep"/> classifies it; Temporal retries infrastructure.</summary>
    internal static T Must<T>(ProviderResult<T> result, string? what = null)
    {
        if (result.Ok)
            return result.Value!;
        var (kind, reason) = result.Error!.ForStep();
        var message = what is null ? reason : $"{what}: {reason}";
        throw kind switch
        {
            null => new ApplicationFailureException(message, errorType: "infrastructure"),
            StepOutcome.CannotAnswer => new StepCannotAnswerException(message),
            _ => new StepWorkException(message),
        };
    }
}

/// <summary>One execution of the lifecycle. Its fields are rebuilt from durable state on every activity attempt.</summary>
sealed partial class Run(AgentActivities owner, StepCall call, string instance, IAgentRuntimeProvider runtime, ISandboxProvider sandboxes, IVcsProvider vcs, ActivityExecutionContext context)
{
    readonly AgentStepSpec spec = call.Agent!;
    readonly AgentStepSettings settings = call.Agent!.Settings;
    readonly string key = call.Step.IdempotencyKey;
    readonly AgentPaths paths = AgentPaths.Default;
    readonly List<string> events = [];
    readonly CancellationToken ct = context.CancellationToken;
    RepoRef repo = null!;
    string workBranch = "";
    string hiddenRef = "";
    string startRevision = "";
    string baseline = "";
    string? hiddenRevision;
    string lastPushed = "";
    SandboxHandle sandbox = null!;
    bool hasSandbox;
    bool reattached;
    DateTimeOffset deadline = DateTimeOffset.MaxValue;
    WorkingCopyRef copy = null!;
    AgentTask task = null!;
    AgentLimits limits = null!;
    string parentBranch = "";
    RepositoryManifest? manifest;

    /// <summary>The accepted report's artifacts as the agent named them, paths in its output folder.</summary>
    IReadOnlyDictionary<string, string> reportedPaths = new Dictionary<string, string>();
    bool Writes => settings.WriteAccess != "none" && settings.Push;

    public async Task<StepOutcome> ExecuteAsync()
    {
        if (spec.Branches.Count == 0)
            throw new StepCannotAnswerException("the agent step names no repository");
        repo = new RepoRef(spec.Branches.Keys.First());
        workBranch = spec.Branches[repo.FullName];
        hiddenRef = WorkRefs.Hidden(call.Step.WorkRunId ?? call.Step.RunId, call.Step.StepId);
        await RecordAsync(new RecordBatch(AgentSteps:
        [
            new AgentStepRecord(key, call.Step.RunId, spec.WorkflowId, call.Step.StepId, settings.Level, call.Contract, settings.Limits, DateTimeOffset.UtcNow),
        ]));
        var token = owner.tokens.Issue(new StepClaims(key, call.Step.RunId, spec.WorkflowId, call.Step.StepId, settings.WriteAccess, settings.Tools,
            DateTimeOffset.UtcNow.Add((call.Timeout ?? AgentLimits.DefaultTimeout) + settings.Limits.QuestionsTimeout * settings.Limits.QuestionsMax + TimeSpan.FromHours(2)).ToUnixTimeSeconds(),
            instance));
        limits = new AgentLimits(call.Timeout, settings.Limits.CorrectionTurns, settings.Limits.QuestionsTimeout);
        task = new AgentTask(call.Step, call.What, null, call.Inputs, call.Contract)
        {
            Tools = settings.Tools,
            WriteAccess = settings.WriteAccess,
            Engine = new EngineEndpoints(owner.options.AgentUrls, owner.options.ModelBaseUrl, token),
            Paths = paths,
            Questions = settings.Limits.QuestionsMax > 0,
            Model = spec.Mapping?.Model,
            Planning = settings.Planning,
        };

        try
        {
            var interrupted = await PrepareAsync();
            deadline = await DeadlineAsync();
            var report = await SuperviseAndCollectAsync(interrupted);
            var outcome = await FinishAsync(report);
            await RevokeAsync();
            return outcome;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && hasSandbox && context.CancelReason is ActivityCancelReason.CancelRequested or ActivityCancelReason.GoneFromServer)
        {
            // The step was cancelled (a decided join, an abort): stop the agent, keep its commits on the hidden
            // reference for a later attempt, and remove the sandbox. The workflow waits for this to finish.
            // A worker shutting down is not a cancellation of the step: the sandbox is left for the next worker.
            // A run that has gone (it ended without waiting) will not resume the step either.
            await StopEverythingAsync();
            await RevokeAsync();
            throw;
        }
        catch (Exception e) when (e is StepWorkException or StepCannotAnswerException)
        {
            // The attempt has ended: its commits stay on the hidden reference, its sandbox goes, its token is revoked.
            if (hasSandbox)
                await KeepCommitsAndDisposeAsync();
            await RevokeAsync();
            throw;
        }
    }

    /// <summary>A step's token stops working when its attempt ends (the endpoint refuses a revoked step).</summary>
    Task RevokeAsync() => RecordAsync(new RecordBatch(AgentSteps:
    [
        new AgentStepRecord(key, call.Step.RunId, spec.WorkflowId, call.Step.StepId, settings.Level, call.Contract, settings.Limits, DateTimeOffset.UtcNow, Revoked: true),
    ]));
}
