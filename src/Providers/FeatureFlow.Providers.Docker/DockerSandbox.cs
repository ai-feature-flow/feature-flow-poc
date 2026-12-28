using System.Globalization;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Shared;

namespace FeatureFlow.Providers.Docker;

/// <summary>
/// The local Docker sandbox (docs/06 section 3.1; the solo profile). One container per step, named from the step's key,
/// so a new worker finds it again after a restart (docs/02 section 4.3). Commands and copies are
/// <see cref="ShellSandbox"/>'s, over <c>docker exec</c>.
/// <para>
/// The container's environment holds only what <see cref="SandboxSpec.Environment"/> gives, never a credential (F6). The
/// agent runs as an unprivileged user, so a path made read-only cannot be changed by it. The home directory is created
/// empty, with empty shell startup files (DR19). The container reaches the agent worker as <c>host.docker.internal</c>,
/// and its network is closed at creation to everything but <paramref name="reach"/> (the agent worker, and the hosts of an
/// allowlist) and, with the <c>internet</c> <paramref name="networkAccess"/>, the public internet
/// (<see cref="ShellSandbox.NetworkScript"/>): the container has <c>NET_ADMIN</c> for root's rules, and the agent's user,
/// with no capabilities, cannot change them (M4 follow-up 12).
/// </para>
/// <para>
/// The container is made from <paramref name="image"/>, or from the repository's image when the spec names one that
/// <paramref name="allowedImages"/> allows (<see cref="SandboxImages"/>, LOG 440, 441).
/// </para>
/// <para>
/// The container is limited to <paramref name="cpu"/> CPUs, <paramref name="memory"/> of memory and <paramref name="pids"/>
/// processes and threads, so a runaway command cannot exhaust the machine.
/// </para>
/// </summary>
public sealed class DockerSandbox(string image, string user, decimal cpu, string memory, string pids, Func<IArtifactStoreProvider> store,
    DockerCli? docker = null, IReadOnlyList<Uri>? reach = null, IReadOnlyList<string>? allowedImages = null,
    string networkAccess = NetworkAccessModes.Internet)
    : ShellSandbox(user, store, networkAccess)
{
    public const string Label = "feature-flow.sandbox";
    readonly DockerCli cli = docker ?? new DockerCli();
    readonly IReadOnlyList<Uri> reach = reach ?? [];
    readonly IReadOnlyList<string> allowedImages = allowedImages ?? [];

    bool Internet => NetworkAccess == NetworkAccessModes.Internet;

    public override ProviderDescription Describe() => new("sandbox", "docker", "0.2.0");

    public override async Task<ProviderResult<Unit>> CheckAsync(CancellationToken cancellationToken)
    {
        var run = await cli.RunAsync(["image", "inspect", image, "--format", "{{.Id}}"], cancellationToken);
        if (!run.Ok)
            return new ProviderResult<Unit>(default, run.Error);
        return run.Value!.Exit == 0
            ? ProviderResult<Unit>.Success(default)
            : ProviderResult<Unit>.Failure("not_found", $"the sandbox image {image} is not present: build it first");
    }

    public override async Task<ProviderResult<SandboxHandle>> CreateAsync(SandboxSpec spec, CancellationToken cancellationToken)
    {
        var name = NameOf(spec.Key);
        if ((await AttachAsync(spec.Key, cancellationToken)) is { Ok: true } existing)
            return existing;
        var chosen = SandboxImages.Choose(spec, image, allowedImages);
        if (!chosen.Ok)
            return new ProviderResult<SandboxHandle>(null, chosen.Error);
        var arguments = new List<string>
        {
            "create", "--name", name, "--label", $"{Label}=1", "--label", $"{Label}.key={spec.Key}",
            "--add-host", "host.docker.internal:host-gateway", "--cap-add", "NET_ADMIN", "--init", "-e", $"HOME={spec.Home}",
            // A quota per 100 ms, not --cpus: Docker refuses --cpus above the host's count, so a default could fail on a small machine.
            "--cpu-period", "100000", "--cpu-quota", ((long)(cpu * 100_000)).ToString(CultureInfo.InvariantCulture),
            // The same limit with swap: Docker otherwise allows as much swap again.
            "--memory", memory, "--memory-swap", memory, "--pids-limit", pids,
        };
        foreach (var (key, value) in spec.Environment)
            arguments.AddRange(["-e", $"{key}={value}"]);
        arguments.AddRange([chosen.Value!, "sleep", "infinity"]);
        if (await Docker(arguments, "create", cancellationToken) is { } created)
            return created.Convert<SandboxHandle>();
        if (await Docker(["start", name], "start", cancellationToken) is { } started)
            return started.Convert<SandboxHandle>();
        var handle = new SandboxHandle(name, "docker");
        // The network is closed before anything else runs in the container; a failure removes it rather than leave it open.
        if (await Check(ExecAsync(handle, NetworkScript(reach, Internet), null, cancellationToken), "close its network") is { } open)
        {
            await DisposeAsync(handle, CancellationToken.None);
            return open.Convert<SandboxHandle>();
        }

        if (await PrepareAsync(handle, spec, cancellationToken) is { } failed)
            return failed.Convert<SandboxHandle>();
        return ProviderResult<SandboxHandle>.Success(handle);
    }

    public override async Task<ProviderResult<SandboxHandle>> AttachAsync(string key, CancellationToken cancellationToken)
    {
        var name = NameOf(key);
        var inspect = await cli.RunAsync(["inspect", "--format", "{{.State.Running}}", name], cancellationToken);
        if (!inspect.Ok)
            return new ProviderResult<SandboxHandle>(null, inspect.Error);
        if (inspect.Value!.Exit != 0)
            return ProviderResult<SandboxHandle>.Failure("not_found", $"no sandbox for {key}");
        var handle = new SandboxHandle(name, "docker");
        if (inspect.Value.Text.Trim() != "true" && await Docker(["start", name], "start", cancellationToken) is { } failed)
            return failed.Convert<SandboxHandle>();
        // Every attach makes sure the network is closed: a restarted container starts with no rules, and an earlier attach
        // may have started it and failed before closing it (review R2, F1).
        if (await Check(ExecAsync(handle, EnsureNetworkScript(reach, Internet), null, cancellationToken), "close its network") is { } open)
            return open.Convert<SandboxHandle>();
        return ProviderResult<SandboxHandle>.Success(new SandboxHandle(name, "docker"));
    }

    public override async Task<ProviderResult<Unit>> DisposeAsync(SandboxHandle sandbox, CancellationToken cancellationToken)
    {
        var run = await cli.RunAsync(["rm", "-f", sandbox.Id], cancellationToken);
        return run.Ok ? ProviderResult<Unit>.Success(default) : new ProviderResult<Unit>(default, run.Error);
    }

    protected override async Task<ProviderResult<ShellRun>> ExecAsync(SandboxHandle sandbox, string script, Stream? input, CancellationToken cancellationToken)
    {
        List<string> arguments = input is null ? ["exec", "-u", "root", sandbox.Id, "sh", "-c", script] : ["exec", "-i", "-u", "root", sandbox.Id, "sh", "-c", script];
        var run = await cli.RunAsync(arguments, cancellationToken, input);
        return run.Ok ? ProviderResult<ShellRun>.Success(new ShellRun(run.Value!.Exit, run.Value.Output, run.Value.Error)) : new ProviderResult<ShellRun>(null, run.Error);
    }

    async Task<ProviderResult<Unit>?> Docker(IReadOnlyList<string> arguments, string what, CancellationToken cancellationToken)
    {
        var run = await cli.RunAsync(arguments, cancellationToken);
        if (!run.Ok)
            return new ProviderResult<Unit>(default, run.Error);
        return run.Value!.Exit == 0 ? null : ProviderResult<Unit>.Failure("server_error", $"docker could not {what}: {run.Value.Error.Trim()}");
    }
}
