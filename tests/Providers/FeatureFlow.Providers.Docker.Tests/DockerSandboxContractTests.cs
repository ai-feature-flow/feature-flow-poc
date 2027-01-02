using System.Net;
using System.Net.Sockets;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Contracts;
using FeatureFlow.Providers.Local;

namespace FeatureFlow.Providers.Docker.Tests;

/// <summary>
/// The sandbox contract against the Docker sandbox. The agent worker is a listener on this machine, reached as
/// <c>host.docker.internal</c>; the forbidden endpoints stand for what else runs beside it: another port of the same host
/// (a store, Temporal), a service bound to the host's loopback, and a neighbouring container on the Docker network.
/// Docker Desktop's networks are in 192.168/16 and 172.16/12 and give containers no IPv6, so the rules for 10/8 and for
/// IPv6 are not exercised here (review R2); the Kubernetes contract runs against 10/8 (k3d's pods and services).
/// </summary>
[Trait("Category", "Integration")]
public sealed class DockerSandboxContractTests : SandboxContract
{
    public const string Image = "feature-flow-sandbox:m8";

    readonly TcpListener worker = Listen(IPAddress.Any);
    readonly TcpListener store = Listen(IPAddress.Any);
    readonly TcpListener loopback = Listen(IPAddress.Loopback);
    readonly string folder = Directory.CreateTempSubdirectory("ff-docker-contract-").FullName;
    readonly DockerSandbox sandboxes;
    readonly FileSystemArtifactStore artifacts;
    string neighbour = "";
    string neighbourAddress = "";

    public DockerSandboxContractTests()
    {
        artifacts = new FileSystemArtifactStore(folder);
        sandboxes = new DockerSandbox(Image, "node", 1, "1g", "1024", () => artifacts, reach: [Reachable]);
    }

    protected override ISandboxProvider WithNetworkAccess(string networkAccess) => new DockerSandbox(Image, "node", 1, "1g", "1024", () => artifacts,
        reach: networkAccess == NetworkAccessModes.Allowlist ? [Reachable, Listed] : [Reachable], networkAccess: networkAccess);

    static TcpListener Listen(IPAddress address)
    {
        var listener = new TcpListener(address, 0);
        listener.Start();
        return listener;
    }

    static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    protected override ISandboxProvider Sandboxes => sandboxes;
    protected override IArtifactStoreProvider Store => artifacts;
    protected override Uri Reachable => new($"http://host.docker.internal:{Port(worker)}");

    protected override IReadOnlyList<Uri> Forbidden =>
    [
        new($"http://host.docker.internal:{Port(store)}"),
        new($"http://host.docker.internal:{Port(loopback)}"),
        new($"http://{neighbourAddress}:8080"),
    ];

    public override async ValueTask InitializeAsync()
    {
        await DockerImage.EnsureAsync(Image);
        neighbour = "ff-contract-neighbour-" + Guid.NewGuid().ToString("N")[..12];
        var cli = new DockerCli();
        var started = (await cli.RunAsync(["run", "-d", "--rm", "--name", neighbour, Image, "node", "-e", "require('net').createServer(s=>s.end()).listen(8080)"], Ct)).Unwrap();
        Assert.True(started.Exit == 0, started.Error);
        neighbourAddress = (await cli.RunAsync(["inspect", "--format", "{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}", neighbour], Ct)).Unwrap().Text.Trim();
        await base.InitializeAsync();
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await new DockerCli().RunAsync(["rm", "-f", neighbour], CancellationToken.None);
        worker.Stop();
        store.Stop();
        loopback.Stop();
        Directory.Delete(folder, recursive: true);
    }

    /// <summary>Agents reach for Python by habit, so the base image has it (docs/06 section 3.1).</summary>
    [Fact]
    public async Task The_agents_user_can_run_python()
    {
        var (exit, output) = await RunAsync("python3 --version");

        Assert.True(exit == 0, output);
        Assert.StartsWith("Python 3.", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// Review R2, F1: a container that runs without its rules (restarted by Docker, or started by an attach that failed
    /// before closing its network) is closed again by the next attach.
    /// </summary>
    [Fact]
    public async Task A_container_running_without_its_rules_is_closed_again_on_attach()
    {
        var cli = new DockerCli();
        Assert.Equal(0, (await cli.RunAsync(["restart", "-t", "0", Sandbox.Id], Ct)).Unwrap().Exit);

        Ok(await Sandboxes.AttachAsync(Key, Ct));

        foreach (var endpoint in Forbidden)
            Assert.False(await ConnectsAsync(endpoint), $"after the restart, the sandbox reaches {endpoint}");
        Assert.True(await ConnectsAsync(Reachable));
    }

    /// <summary>
    /// With <c>none</c> no name is looked up, since a lookup can carry data out; a restarted container is closed the same way;
    /// and a sandbox already running keeps its access when a worker with another setting attaches to it.
    /// </summary>
    [Fact]
    public async Task A_closed_sandbox_looks_up_no_name_and_stays_closed_after_a_restart_or_a_changed_setting()
    {
        var closed = WithNetworkAccess(NetworkAccessModes.None);
        var key = Key + "/closed";
        var sandbox = Ok(await closed.CreateAsync(new SandboxSpec(key, Home, new Dictionary<string, string>(), []), Ct));
        try
        {
            Assert.Equal(0, (await RunAsync("getent hosts github.com")).Exit);
            Assert.NotEqual(0, (await RunAsync("getent hosts github.com", sandbox: sandbox)).Exit);

            Ok(await WithNetworkAccess(NetworkAccessModes.Internet).AttachAsync(key, Ct));
            Assert.False(await ConnectsAsync(Listed, sandbox));

            Assert.Equal(0, (await new DockerCli().RunAsync(["restart", "-t", "0", sandbox.Id], Ct)).Unwrap().Exit);
            Ok(await closed.AttachAsync(key, Ct));
            Assert.False(await ConnectsAsync(new Uri("https://1.1.1.1"), sandbox));
            Assert.True(await ConnectsAsync(Reachable, sandbox));
        }
        finally
        {
            await closed.DisposeAsync(sandbox, CancellationToken.None);
        }
    }

    [Fact]
    public async Task The_neighbouring_container_is_reachable_without_the_rules()
    {
        // The control for the forbidden endpoints: a container on the same network with no rules of its own reaches them.
        var cli = new DockerCli();
        var probe = await cli.RunAsync(["run", "--rm", "--add-host", "host.docker.internal:host-gateway", Image, "bash", "-c",
            $"timeout 8 bash -c '</dev/tcp/{neighbourAddress}/8080' && timeout 8 bash -c '</dev/tcp/host.docker.internal/{Port(store)}'"], Ct);

        Assert.Equal(0, probe.Unwrap().Exit);
    }
}

/// <summary>The sandbox image, built from the repository's Dockerfile when it is not present.</summary>
public static class DockerImage
{
    static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task EnsureAsync(string image)
    {
        await Gate.WaitAsync();
        try
        {
            var cli = new DockerCli();
            if ((await cli.RunAsync(["image", "inspect", image], CancellationToken.None)).Unwrap().Exit == 0)
                return;
            var folder = Path.Combine(Repository.Root, "src", "Providers", "FeatureFlow.Providers.Docker");
            var built = (await cli.RunAsync(["build", "-q", "-t", image, "-f", Path.Combine(folder, "sandbox.Dockerfile"), folder], CancellationToken.None,
                timeout: TimeSpan.FromMinutes(20))).Unwrap();
            Assert.True(built.Exit == 0, "the sandbox image did not build: " + built.Error);
        }
        finally
        {
            Gate.Release();
        }
    }
}
