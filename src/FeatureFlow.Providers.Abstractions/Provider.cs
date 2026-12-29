using FeatureFlow.Model;

namespace FeatureFlow.Providers.Abstractions;

/// <summary>The error classes of docs/06 section 1.1.</summary>
public enum ProviderErrorClass
{
    Infrastructure,
    Work,
}

/// <summary>
/// An expected failure: a reason from docs/06 section 1.1 and a message. Exceptions are programming errors.
/// <paramref name="Hint"/> is what the failing provider tells a person to check when the error is a configuration
/// fault (LOG 451); without one, <see cref="DefaultHint"/> is used.
/// </summary>
public sealed record ProviderError(string Reason, string Message, TimeSpan? RetryAfter = null, string? Hint = null)
{
    /// <summary>The hint of a provider that gives none of its own: it names no particular system.</summary>
    public const string DefaultHint = "Check the provider's configuration: its credential, and the permissions that credential holds";

    static readonly HashSet<string> InfrastructureReasons =
        ["unreachable", "server_error", "internal_error", "timeout", "rate_limited", "unauthenticated", "forbidden"];

    public ProviderErrorClass Class => InfrastructureReasons.Contains(Reason) ? ProviderErrorClass.Infrastructure : ProviderErrorClass.Work;

    /// <summary>
    /// docs/06 section 1.1: <c>unauthenticated</c> and <c>forbidden</c> are almost always a configuration fault (a revoked
    /// App, a missing permission, a wrong key), which retrying for ever would hide. A provider retries once, after
    /// <see cref="FreshCredentialDelay"/>, with a freshly issued credential; what still reaches the engine stops for a person (LOG 147).
    /// </summary>
    public bool IsConfigurationFault => Reason is "unauthenticated" or "forbidden";

    /// <summary>How long a provider waits before its one fresh-credential retry: a newly minted token can take a moment to be accepted.</summary>
    public static readonly TimeSpan FreshCredentialDelay = TimeSpan.FromSeconds(2);

    /// <summary>What a person is told about a configuration fault: the failing provider's hint, or the default.</summary>
    public string DescribeFault() =>
        $"a configuration fault ({Reason}: {Message}). {Hint ?? DefaultHint}. Retry once it is fixed";

    /// <summary>
    /// What this error means for the step that met it (docs/06 section 1.1): how the step ends, and the reason a person reads.
    /// A configuration fault stops for a person; any other infrastructure error ends nothing (null) and is retried; any
    /// other error is a work failure, unless the provider says it cannot answer.
    /// </summary>
    public (string? Kind, string Reason) ForStep() =>
        IsConfigurationFault ? (StepOutcome.CannotAnswer, DescribeFault())
        : (Class == ProviderErrorClass.Infrastructure ? null : Reason == StepOutcome.CannotAnswer ? StepOutcome.CannotAnswer : StepOutcome.WorkFailed,
            $"{Reason}: {Message}");

    /// <summary>This error with the provider's configuration-fault hint, unless it is not such a fault or already has one.</summary>
    public ProviderError WithFaultHint(string hint) => IsConfigurationFault && Hint is null ? this with { Hint = hint } : this;
}

public readonly record struct Unit;

/// <summary>A provider method's result: a value, or a classified error (docs/06 section 1).</summary>
public sealed record ProviderResult<T>(T? Value, ProviderError? Error)
{
    public bool Ok => Error is null;

    public static ProviderResult<T> Success(T value) => new(value, null);

    public static ProviderResult<T> Failure(string reason, string message) => new(default, new ProviderError(reason, message));

    /// <summary>This result with the provider's configuration-fault hint on its error (<see cref="ProviderError.WithFaultHint"/>).</summary>
    public ProviderResult<T> WithFaultHint(string hint) => Error is null ? this : this with { Error = Error.WithFaultHint(hint) };

    public T Unwrap() => Error is null ? Value! : throw new ProviderException(Error);
}

/// <summary>Thrown by <see cref="ProviderResult{T}.Unwrap"/>; carries the classified error to the caller's classification.</summary>
public sealed class ProviderException(ProviderError error) : Exception($"{error.Reason}: {error.Message}")
{
    public ProviderError Error { get; } = error;
}

/// <summary>What a provider says about itself (docs/06 section 1): its type, name and version.</summary>
public sealed record ProviderDescription(string Type, string Name, string Version);

/// <summary>The base interface of every provider (docs/06 section 1).</summary>
public interface IProvider
{
    ProviderDescription Describe();

    /// <summary>Called at startup and at run start: is the provider usable?</summary>
    Task<ProviderResult<Unit>> CheckAsync(CancellationToken cancellationToken);
}

/// <summary>
/// What a factory receives: the instance's settings, the configuration file's folder, and the default
/// instance of another provider type, for a provider that needs one (a runtime writing artifacts).
/// </summary>
public sealed record ProviderContext(ProviderInstanceConfig Instance, string BaseDirectory, Func<string, IProvider?> Provider)
{
    public string? Setting(string key) => Instance.Settings[key] is Model.Yaml.YScalar { IsNull: false } s ? s.Text : null;

    public string RequiredSetting(string key) =>
        Setting(key) ?? throw new InvalidOperationException($"providers.{Instance.Type}.instances.{Instance.Name} needs '{key}'");

    /// <summary>A setting that is a list of strings; empty when it is absent. Anything else, or an item that is not a string, is refused.</summary>
    public IReadOnlyList<string> SettingList(string key) => Instance.Settings[key] switch
    {
        null or Model.Yaml.YScalar { IsNull: true } => [],
        Model.Yaml.YSeq items => items.Items.Select((item, i) => item is Model.Yaml.YScalar { IsNull: false } s ? s.Text
            : throw new InvalidOperationException($"providers.{Instance.Type}.instances.{Instance.Name}.{key}[{i}] must be a string, not {item.Describe()}")).ToList(),
        var other => throw new InvalidOperationException($"providers.{Instance.Type}.instances.{Instance.Name}.{key} must be a list of strings, not {other.Describe()}"),
    };

    /// <summary>A path setting, relative to the configuration file's folder.</summary>
    public string? PathSetting(string key) => Setting(key) is { } p ? Path.GetFullPath(Path.Combine(BaseDirectory, p)) : null;

    /// <summary>
    /// The engine's URLs a sandbox must reach: the agent worker's <c>urls</c> and its <c>model_base_url</c> (docs/07 section 2).
    /// A sandbox provider allows these whatever its <see cref="NetworkAccessModes"/>, and nothing else on the worker's host
    /// or network.
    /// </summary>
    public IReadOnlyList<Uri> SandboxReach { get; init; } = [];
}

/// <summary>
/// Creates one kind of provider for one type, by the kind name configuration uses (docs/06 section 4). A
/// development-only factory (a test double) is refused at composition unless the installation sets <c>development: true</c>.
/// </summary>
public sealed record ProviderFactory(string Type, string Kind, IReadOnlyList<string> Settings, Func<ProviderContext, IProvider> Create,
    bool DevelopmentOnly = false)
{
    /// <summary>
    /// For an agent runtime: reads a stored transcript as turns, or gives null for a text that is not its CLI's output. The
    /// API asks each runtime in the host, configured or not, so an old run's transcript stays readable. Null: it reads none.
    /// </summary>
    public Func<string, AgentTurns?>? ReadTranscript { get; init; }
}
