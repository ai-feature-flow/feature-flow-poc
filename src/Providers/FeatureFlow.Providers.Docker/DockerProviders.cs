using System.Globalization;
using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Providers.Docker;

/// <summary>The factories of this package, by type and kind, for a host to register (docs/06 section 4).</summary>
public static class DockerProviders
{
    public static IReadOnlyList<ProviderFactory> Factories { get; } =
    [
        new("sandbox", "docker", ["image", "allowed_images", "user", "cpu", "memory", "pids", "docker"], c => new DockerSandbox(
            c.RequiredSetting("image"),
            c.Setting("user") ?? "node",
            Cpu(c),
            c.Setting("memory") ?? "4g",
            c.Setting("pids") ?? "2048",
            () => c.Provider("artifact_store") as IArtifactStoreProvider ?? throw new InvalidOperationException("the Docker sandbox needs an artifact store"),
            new DockerCli(c.Setting("docker") ?? "docker"),
            c.SandboxReach,
            c.SettingList("allowed_images"))),
    ];

    static decimal Cpu(ProviderContext c) =>
        decimal.TryParse(c.Setting("cpu") ?? "2", NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var cpu)
            ? cpu
            : throw new InvalidOperationException($"providers.{c.Instance.Type}.instances.{c.Instance.Name}.cpu must be a number of CPUs, such as 2 or 1.5");
}
