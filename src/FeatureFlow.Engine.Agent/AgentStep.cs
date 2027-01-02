using System.Text;
using System.Text.Json;
using FeatureFlow.Library;
using FeatureFlow.Model.Plans;
using FeatureFlow.Providers.Abstractions;
using Temporalio.Activities;
using Temporalio.Exceptions;

namespace FeatureFlow.Engine.Agent;

/// <summary>
/// What the parts of one agent step share: the step, the providers it runs on, its cancellation, its events and its
/// records. Nothing here changes during the attempt but <see cref="Events"/>, which the parts only add to.
/// </summary>
internal sealed class AgentStep(StepCall call, ProviderSet providers, ISandboxProvider sandboxes, IVcsProvider vcs, ActivityExecutionContext context)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public StepCall Call => call;

    public AgentStepSpec Spec { get; } = call.Agent!;

    public AgentStepSettings Settings => Spec.Settings;

    public string Key => call.Step.IdempotencyKey;

    /// <summary>This activity attempt, apart from every other of the step, which share its key.</summary>
    public string Attempt { get; } = Guid.NewGuid().ToString("N");

    public AgentPaths Paths => AgentPaths.Default;

    /// <summary>The repository the step works in, and the run's work branch there.</summary>
    public RepoRef Repo { get; } = new(call.Agent!.Branches.Keys.FirstOrDefault() ?? throw new StepCannotAnswerException("the agent step names no repository"));

    public string WorkBranch => Spec.Branches[Repo.FullName];

    /// <summary>Whether the step's commits are kept: its role may write, and the step pushes.</summary>
    public bool Writes => Settings.WriteAccess != "none" && Settings.Push;

    public ProviderSet Providers => providers;

    public ISandboxProvider Sandboxes => sandboxes;

    public IVcsProvider Vcs => vcs;

    public IRecordStoreProvider Records => providers.Required<IRecordStoreProvider>("record_store");

    public IArtifactStoreProvider Store => providers.Required<IArtifactStoreProvider>("artifact_store");

    public ActivityExecutionContext Context => context;

    /// <summary>Cancelled when the step is, or its worker shuts down: what cleans up after that does not use it.</summary>
    public CancellationToken Token => context.CancellationToken;

    /// <summary>What happened, for the step's outcome.</summary>
    public List<string> Events { get; } = [];

    public async Task<string> TextAsync(string reference)
    {
        await using var stream = Must(await Store.GetAsync(new ArtifactRef(reference), Token));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync(Token);
    }

    /// <summary>The run's library lock.</summary>
    public async Task<LibraryLock> LockAsync() => JsonSerializer.Deserialize<LibraryLock>(await TextAsync(Spec.LockRef), Json)!;

    public async Task<IReadOnlyList<AgentEventRecord>> EventsAsync(CancellationToken? cancellationToken = null) =>
        Must(await Records.QueryAsync<AgentEventRecord>(Queries.AgentEvents, new Dictionary<string, string> { ["step_key"] = Key },
            cancellationToken ?? Token));

    public async Task<IReadOnlyList<ReportRecord>> ReportsAsync() =>
        Must(await Records.QueryAsync<ReportRecord>(Queries.Reports, new Dictionary<string, string> { ["step_key"] = Key }, Token));

    /// <summary>
    /// Whether a newer attempt has recorded itself as the step's latest: Temporal gave up on this one, though its worker
    /// lives. An attempt asked to cancel is never superseded, since Temporal asks only the one it is waiting for.
    /// </summary>
    public async Task<bool> IsSupersededAsync() =>
        context.CancelReason != ActivityCancelReason.CancelRequested
        && Must(await Records.QueryAsync<AgentStepRecord>(Queries.AgentStep, new Dictionary<string, string> { ["step_key"] = Key }, CancellationToken.None))
            .FirstOrDefault() is { } latest && latest.Attempt != Attempt;

    public async Task RecordAsync(RecordBatch batch) => Must(await Records.AppendAsync(batch, CancellationToken.None));

    public Task EventAsync(string kind, string detail, AgentEventData? data = null) =>
        RecordAsync(new RecordBatch(AgentEvents: [new AgentEventRecord(Key, kind, detail, DateTimeOffset.UtcNow, data)]));

    public static string Trim(string text) => text.Length > 300 ? text[..300] + "..." : text;

    /// <summary>The manifest's <c>setup</c> or <c>after_changes</c> commands, in the checkout as the agent's user. A failing one fails the attempt.</summary>
    public async Task ManifestCommandsAsync(SandboxHandle sandbox, IReadOnlyList<string> commands, string section)
    {
        foreach (var command in commands)
        {
            var run = Must(await sandboxes.RunAsync(sandbox, new SandboxCommand(["sh", "-c", command], null, Paths.Checkout),
                $"{Key}/{section}/{Guid.NewGuid():N}", Token, TimeSpan.FromMinutes(30)), $"run {section}");
            if (run.Exit != 0)
                throw new StepWorkException($"the manifest's {section} command '{command}' exited {run.Exit}: {Trim(run.Output)}");
            Events.Add($"{section}: {command}");
        }
    }

    /// <summary>A provider result's value, or its error thrown as <see cref="ProviderError.ForStep"/> classifies it; Temporal retries infrastructure.</summary>
    public static T Must<T>(ProviderResult<T> result, string? what = null)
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
