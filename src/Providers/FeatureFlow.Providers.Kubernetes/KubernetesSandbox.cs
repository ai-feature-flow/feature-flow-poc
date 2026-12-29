using System.Text;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Shared;
using k8s;
using k8s.Autorest;
using k8s.Models;

namespace FeatureFlow.Providers.Kubernetes;

/// <summary>
/// The Kubernetes pod sandbox (docs/06 section 3.1; the team profile). One pod per sandbox, named from the step's key, so a
/// new worker finds it again (docs/02 section 4.3); commands and copies are <see cref="ShellSandbox"/>'s, over the API's exec.
/// <para>
/// The pod has CPU and memory limits, the default seccomp profile, no privilege escalation, no service account token and no service environment variables, so it holds no
/// credential to the cluster and no list of its services (F6). Its <c>/ff</c> folder is an <c>emptyDir</c>, so a restarted
/// container keeps the step's work and its commands read as lost, as a restarted Docker container's do. Its network is the
/// <see cref="NetworkPolicyName"/> policy's, which selects every sandbox pod by <see cref="AppLabel"/>: DNS and the agent
/// worker, nothing else in the cluster or on its nodes. Policies add up, so for <c>internet</c> and <c>allowlist</c> a second
/// policy, <c>feature-flow-sandbox-&lt;mode&gt;</c>, opens more to the pods whose <see cref="NetworkAccessLabel"/> names it.
/// <see cref="CheckAsync"/> refuses to start without the mode's policies, so a sandbox is never created with an open network.
/// </para>
/// <para>
/// The pod's image is <paramref name="image"/>, or the repository's when the spec names one that
/// <paramref name="allowedImages"/> allows (<see cref="SandboxImages"/>, LOG 440, 441).
/// </para>
/// </summary>
public sealed class KubernetesSandbox(IKubernetes client, string @namespace, string image, string user, string cpu, string memory,
    Func<IArtifactStoreProvider> store, IReadOnlyList<string>? allowedImages = null, string networkAccess = NetworkAccessModes.Internet)
    : ShellSandbox(user, store, networkAccess)
{
    public const string AppLabel = "feature-flow-sandbox";
    public const string NetworkPolicyName = "feature-flow-sandbox";
    public const string NetworkAccessLabel = "feature-flow/network-access";
    public const string KeyAnnotation = "feature-flow.sandbox/key";
    const string Container = "sandbox";

    public override ProviderDescription Describe() => new("sandbox", "kubernetes", "0.1.0");

    public override Task<ProviderResult<Unit>> CheckAsync(CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            string[] names = NetworkAccess == NetworkAccessModes.None ? [NetworkPolicyName] : [NetworkPolicyName, $"{NetworkPolicyName}-{NetworkAccess}"];
            foreach (var name in names)
            {
                try
                {
                    await Call(() => client.NetworkingV1.ReadNamespacedNetworkPolicyAsync(name, @namespace, cancellationToken: cancellationToken));
                }
                catch (ProviderException e) when (e.Error.Reason == "not_found")
                {
                    throw ProviderCall.Failure("not_found",
                        $"the network policy {name} is not in namespace {@namespace}: apply sandbox-network-policy.yaml, and for network_access: allowlist a policy "
                        + "with your addresses (deploy/README.md), before any sandbox is created");
                }
            }
        });

    public override Task<ProviderResult<SandboxHandle>> CreateAsync(SandboxSpec spec, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            var name = NameOf(spec.Key);
            var existing = await AttachAsync(spec.Key, cancellationToken);
            if (existing.Ok || existing.Error!.Reason != "not_found")
                return existing.Unwrap();
            var chosen = SandboxImages.Choose(spec, image, allowedImages ?? []).Unwrap();
            try
            {
                await Call(() => client.CoreV1.CreateNamespacedPodAsync(Pod(name, spec, chosen), @namespace, cancellationToken: cancellationToken));
            }
            catch (ProviderException e) when (e.Error.Reason == "conflict")
            {
                // Made by another attempt of the same step: wait for it.
            }

            var handle = new SandboxHandle(name, "kubernetes");
            await RunningAsync(name, cancellationToken);
            await PrepareAsync(handle, spec, cancellationToken);
            return handle;
        });

    V1Pod Pod(string name, SandboxSpec spec, string podImage) => new()
    {
        Metadata = new V1ObjectMeta
        {
            Name = name,
            Labels = new Dictionary<string, string> { ["app.kubernetes.io/name"] = AppLabel, [NetworkAccessLabel] = NetworkAccess! },
            Annotations = new Dictionary<string, string> { [KeyAnnotation] = spec.Key },
        },
        Spec = new V1PodSpec
        {
            AutomountServiceAccountToken = false,
            EnableServiceLinks = false,
            RestartPolicy = "Always",
            TerminationGracePeriodSeconds = 5,
            Containers =
            [
                new V1Container
                {
                    Name = Container,
                    Image = podImage,
                    ImagePullPolicy = "IfNotPresent",
                    Command = ["tini", "--", "sleep", "infinity"],
                    Env = spec.Environment.Select(kv => new V1EnvVar { Name = kv.Key, Value = kv.Value }).Prepend(new V1EnvVar { Name = "HOME", Value = spec.Home }).ToList(),
                    Resources = new V1ResourceRequirements
                    {
                        Limits = new Dictionary<string, ResourceQuantity> { ["cpu"] = new(cpu), ["memory"] = new(memory) },
                        // Review R2, F5: a request below the limit, so a pod left behind reserves little (no sweeper yet).
                        Requests = new Dictionary<string, ResourceQuantity> { ["cpu"] = new("100m"), ["memory"] = new("256Mi") },
                    },
                    VolumeMounts = [new V1VolumeMount { Name = "ff", MountPath = "/ff" }],
                    // Review R2, F4: the runtime's default seccomp profile, and no process gains privileges it was not started with.
                    SecurityContext = new V1SecurityContext
                    {
                        SeccompProfile = new V1SeccompProfile { Type = "RuntimeDefault" },
                        AllowPrivilegeEscalation = false,
                    },
                },
            ],
            Volumes = [new V1Volume { Name = "ff", EmptyDir = new V1EmptyDirVolumeSource() }],
        },
    };

    /// <summary>Waits for the pod's container to run; a pod that cannot (an image that does not pull) is a server error, after the create timeout.</summary>
    async Task RunningAsync(string name, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(5);
        while (true)
        {
            var pod = await Call(() => client.CoreV1.ReadNamespacedPodAsync(name, @namespace, cancellationToken: cancellationToken));
            if (pod.Status?.Phase == "Running" && pod.Status.ContainerStatuses?.FirstOrDefault()?.Ready == true)
                return;
            if (pod.Status?.Phase is "Failed" or "Succeeded")
                throw ProviderCall.Failure("server_error", $"the sandbox pod {name} ended: {pod.Status.Reason} {pod.Status.Message}");
            if (DateTimeOffset.UtcNow > deadline)
            {
                var waiting = pod.Status?.ContainerStatuses?.FirstOrDefault()?.State?.Waiting;
                throw ProviderCall.Failure("timeout", $"the sandbox pod {name} is not running: {waiting?.Reason} {waiting?.Message}");
            }

            await Task.Delay(500, cancellationToken);
        }
    }

    public override Task<ProviderResult<SandboxHandle>> AttachAsync(string key, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            var name = NameOf(key);
            V1Pod? pod;
            try
            {
                pod = await Call(() => client.CoreV1.ReadNamespacedPodAsync(name, @namespace, cancellationToken: cancellationToken));
            }
            catch (ProviderException e) when (e.Error.Reason == "not_found")
            {
                pod = null;
            }

            if (pod is null || pod.Metadata.DeletionTimestamp is not null)
                throw ProviderCall.Failure("not_found", $"no sandbox for {key}");
            await RunningAsync(name, cancellationToken);
            return new SandboxHandle(name, "kubernetes");
        });

    public override Task<ProviderResult<Unit>> DisposeAsync(SandboxHandle sandbox, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            try
            {
                await Call(() => client.CoreV1.DeleteNamespacedPodAsync(sandbox.Id, @namespace, gracePeriodSeconds: 0, cancellationToken: cancellationToken));
            }
            catch (ProviderException e) when (e.Error.Reason == "not_found")
            {
            }
        });

    protected override async Task<ShellRun> ExecAsync(SandboxHandle sandbox, string script, Stream? input, CancellationToken cancellationToken)
    {
        var output = new MemoryStream();
        var error = new MemoryStream();
        var exit = await Call(() => client.NamespacedPodExecAsync(sandbox.Id, @namespace, Container, ["sh", "-c", script], false, async (stdIn, stdOut, stdErr) =>
        {
            if (input is not null)
            {
                await input.CopyToAsync(stdIn, cancellationToken);
                await stdIn.FlushAsync(cancellationToken);
            }

            await Task.WhenAll(stdOut.CopyToAsync(output, cancellationToken), stdErr.CopyToAsync(error, cancellationToken));
        }, cancellationToken));
        return new ShellRun(exit, output.ToArray(), Encoding.UTF8.GetString(error.ToArray()));
    }

    /// <summary>Calls the API, classifying its failures (docs/06 section 1.1).</summary>
    static async Task<T> Call<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (HttpOperationException e)
        {
            throw ProviderCall.Failure(ProviderHttp.ReasonOf(e.Response.StatusCode), $"the Kubernetes API answered {(int)e.Response.StatusCode}: {e.Response.Content}");
        }
        catch (HttpRequestException e)
        {
            throw ProviderCall.Failure("unreachable", "the Kubernetes API cannot be reached: " + e.Message);
        }
        catch (System.Net.WebSockets.WebSocketException e)
        {
            throw ProviderCall.Failure("unreachable", "the sandbox cannot be reached: " + e.Message);
        }
        catch (KubernetesException e)
        {
            throw ProviderCall.Failure("server_error", "the sandbox command could not run: " + e.Message);
        }
    }
}

/// <summary>The factories of this package, by type and kind, for a host to register (docs/06 section 4).</summary>
public static class KubernetesProviders
{
    public static IReadOnlyList<ProviderFactory> Factories { get; } =
    [
        new("sandbox", "kubernetes", ["image", "allowed_images", "user", "namespace", "cpu", "memory", "context", "network_access"], c => new KubernetesSandbox(
            new k8s.Kubernetes(c.Setting("context") is null && KubernetesClientConfiguration.IsInCluster()
                ? KubernetesClientConfiguration.InClusterConfig()
                : KubernetesClientConfiguration.BuildConfigFromConfigFile(currentContext: c.Setting("context"))),
            c.Setting("namespace") ?? "default",
            c.RequiredSetting("image"),
            c.Setting("user") ?? "node",
            c.Setting("cpu") ?? "2",
            c.Setting("memory") ?? "4Gi",
            () => c.Provider("artifact_store") as IArtifactStoreProvider ?? throw new InvalidOperationException("the Kubernetes sandbox needs an artifact store"),
            c.SettingList("allowed_images"),
            NetworkAccessModes.Read(c))),
    ];
}
