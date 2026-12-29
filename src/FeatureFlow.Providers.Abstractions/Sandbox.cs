using FeatureFlow.Model;

namespace FeatureFlow.Providers.Abstractions;

/// <summary>A sandbox, created by the sandbox provider. <see cref="None"/> stands for no sandbox, where the runtime runs without one.</summary>
public sealed record SandboxHandle(string Id, string Provider)
{
    public static readonly SandboxHandle None = new("none", "none");
}

/// <summary>
/// What a sandbox is created with. <see cref="Home"/> is the runtime's home directory, which the engine creates with
/// startup files it controls, since the runtime's shell reads them; <see cref="Environment"/> holds no credential.
/// <see cref="ReadOnlyPaths"/> are made unwritable for the agent (a read-only checkout). <see cref="Image"/> is the
/// repository's <c>environment.image</c>; null for the provider's own image.
/// </summary>
public sealed record SandboxSpec(
    string Key,
    string Home,
    IReadOnlyDictionary<string, string> Environment,
    IReadOnlyList<string> Folders,
    string? Image = null);

/// <summary>Which image a container sandbox is created from.</summary>
public static class SandboxImages
{
    /// <summary>
    /// The spec's image when it names one the installation allows: the provider's own <paramref name="image"/>, or one
    /// matching a pattern of its <c>allowed_images</c> (<c>*</c> matches any run of characters; case matters, as it does in
    /// an image's name and tag). Any other is refused for a person, as <c>cannot_answer</c>: an agent can edit the
    /// manifest that names the image, and an image of its choosing could lift the sandbox's network limits.
    /// </summary>
    public static ProviderResult<string> Choose(SandboxSpec spec, string image, IReadOnlyList<string> allowed) =>
        spec.Image is not { } wanted || wanted == image ? ProviderResult<string>.Success(image)
        : allowed.Any(pattern => RepositoryPatterns.Matches(pattern, wanted, StringComparison.Ordinal)) ? ProviderResult<string>.Success(wanted)
        : ProviderResult<string>.Failure("cannot_answer",
            $"the repository's environment.image {wanted} is not the sandbox's image {image} and matches none of its allowed_images");
}

/// <summary>
/// What a sandbox reaches besides the engine's endpoints (the agent worker and its model proxy), which it always reaches:
/// a sandbox instance's <c>network_access</c> setting. The worker's own host, network or cluster is
/// reached only where an allowlist names a part of it, such as an internal package mirror.
/// </summary>
public static class NetworkAccessModes
{
    /// <summary>The whole public internet; the default.</summary>
    public const string Internet = "internet";

    /// <summary>Only what the installation names.</summary>
    public const string Allowlist = "allowlist";

    /// <summary>Nothing else.</summary>
    public const string None = "none";

    /// <summary>The instance's setting; anything but the three modes is refused, so a mistyped one never leaves a sandbox open.</summary>
    public static string Read(ProviderContext context) =>
        context.Instance.Settings["network_access"] is null ? Internet : context.Setting("network_access") switch
    {
        Internet => Internet,
        Allowlist => Allowlist,
        None => None,
        var other => throw new InvalidOperationException(
            $"providers.{context.Instance.Type}.instances.{context.Instance.Name}.network_access must be {Internet}, {Allowlist} or {None}, not '{other}'"),
    };
}

/// <summary>A command to run in a sandbox: argument vector, extra environment, working directory, and whether it runs as the agent's user.</summary>
public sealed record SandboxCommand(IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string>? Environment = null, string? WorkingDirectory = null,
    bool AsRoot = false);

public sealed record CommandHandle(SandboxHandle Sandbox, string Key);

/// <summary>A command's state: still running, or ended with an exit code; output after the cursor; or lost (the sandbox restarted).</summary>
public sealed record CommandStatus(bool Running, int? ExitCode, string Output, long Cursor, bool Lost = false);

/// <summary>
/// The sandbox provider (docs/06 section 3.1). Commands are started and polled, never awaited, so a long command
/// survives a worker restart: <see cref="AttachCommandAsync"/> finds it again by key.
/// </summary>
public interface ISandboxProvider : IProvider
{
    /// <summary>The network access of the sandboxes it creates, one of <see cref="NetworkAccessModes"/>; null for a test double that names none.</summary>
    string? NetworkAccess { get; }

    Task<ProviderResult<SandboxHandle>> CreateAsync(SandboxSpec spec, CancellationToken cancellationToken);

    /// <summary>Finds the sandbox created with this key; <c>not_found</c> when it is gone.</summary>
    Task<ProviderResult<SandboxHandle>> AttachAsync(string key, CancellationToken cancellationToken);

    Task<ProviderResult<CommandHandle>> StartCommandAsync(SandboxHandle sandbox, SandboxCommand command, string key, CancellationToken cancellationToken);

    Task<ProviderResult<CommandHandle>> AttachCommandAsync(SandboxHandle sandbox, string key, CancellationToken cancellationToken);

    Task<ProviderResult<CommandStatus>> GetCommandStatusAsync(CommandHandle command, long cursor, CancellationToken cancellationToken);

    Task<ProviderResult<Unit>> CancelCommandAsync(CommandHandle command, CancellationToken cancellationToken);

    /// <summary>Copies an artifact into the sandbox at <paramref name="path"/>, owned by the agent's user unless <paramref name="readOnly"/>.</summary>
    Task<ProviderResult<Unit>> CopyInAsync(SandboxHandle sandbox, ArtifactRef source, string path, bool readOnly, CancellationToken cancellationToken);

    /// <summary>Copies a file out of the sandbox into the artifact store.</summary>
    Task<ProviderResult<ArtifactRef>> CopyOutAsync(SandboxHandle sandbox, string path, CancellationToken cancellationToken);

    /// <summary>Makes a path and everything under it unwritable for the agent's user (a read-only checkout).</summary>
    Task<ProviderResult<Unit>> MakeReadOnlyAsync(SandboxHandle sandbox, string path, CancellationToken cancellationToken);

    Task<ProviderResult<Unit>> DisposeAsync(SandboxHandle sandbox, CancellationToken cancellationToken);
}

public static class SandboxCommands
{
    /// <summary>Runs a short command to its end by starting and polling it: for the engine's own commands (git, mkdir), never the agent.</summary>
    public static async Task<ProviderResult<(int Exit, string Output)>> RunAsync(this ISandboxProvider sandboxes, SandboxHandle sandbox, SandboxCommand command,
        string key, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var started = await sandboxes.StartCommandAsync(sandbox, command, key, cancellationToken);
        if (!started.Ok)
            return new(default, started.Error);
        var handle = started.Value!;
        var output = new System.Text.StringBuilder();
        long cursor = 0;
        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromMinutes(5));
        while (true)
        {
            var status = await sandboxes.GetCommandStatusAsync(handle, cursor, cancellationToken);
            if (!status.Ok)
                return new(default, status.Error);
            output.Append(status.Value!.Output);
            cursor = status.Value.Cursor;
            if (status.Value.Lost)
                return ProviderResult<(int, string)>.Failure("unreachable", $"the command {key} was lost");
            if (!status.Value.Running)
                return ProviderResult<(int, string)>.Success((status.Value.ExitCode ?? -1, output.ToString()));
            if (DateTimeOffset.UtcNow > deadline)
            {
                await sandboxes.CancelCommandAsync(handle, CancellationToken.None);
                return ProviderResult<(int, string)>.Failure("timeout", $"the command {key} did not finish in time");
            }

            await Task.Delay(100, cancellationToken);
        }
    }
}
