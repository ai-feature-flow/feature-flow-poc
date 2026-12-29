using System.Globalization;
using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Providers.Docker;

/// <summary>The factories of this package, by type and kind, for a host to register.</summary>
public static class DockerProviders
{
    public static IReadOnlyList<ProviderFactory> Factories { get; } =
    [
        new("sandbox", "docker", ["image", "allowed_images", "user", "cpu", "memory", "pids", "docker", "network_access", "allowed_hosts"],
            c => new DockerSandbox(
            c.RequiredSetting("image"),
            c.Setting("user") ?? "node",
            Cpu(c),
            c.Setting("memory") ?? "4g",
            c.Setting("pids") ?? "2048",
            () => c.Provider("artifact_store") as IArtifactStoreProvider ?? throw new InvalidOperationException("the Docker sandbox needs an artifact store"),
            new DockerCli(c.Setting("docker") ?? "docker"),
            [.. c.SandboxReach, .. AllowedHosts(c)],
            c.SettingList("allowed_images"),
            NetworkAccessModes.Read(c))),
    ];

    /// <summary>
    /// The hosts <c>network_access: allowlist</c> opens, from <c>allowed_hosts</c>: each a host name or address, with
    /// <c>:port</c> for a port other than 443. The list and the mode go together: one without the other is a mistake.
    /// </summary>
    static IReadOnlyList<Uri> AllowedHosts(ProviderContext c)
    {
        var hosts = c.SettingList("allowed_hosts");
        var where = $"providers.{c.Instance.Type}.instances.{c.Instance.Name}.allowed_hosts";
        if (hosts.Count > 0 != (NetworkAccessModes.Read(c) == NetworkAccessModes.Allowlist))
            throw new InvalidOperationException($"{where} must name at least one host with network_access: allowlist, and is for that mode only");
        return hosts.Select(host => Uri.TryCreate("https://" + host, UriKind.Absolute, out var uri) && uri is { PathAndQuery: "/", UserInfo: "", Fragment: "" }
                && Uri.CheckHostName(uri.IdnHost) != UriHostNameType.Unknown
            ? uri
            : throw new InvalidOperationException(
                $"{where}: '{host}' is not a host name or address, or one with a port, such as registry.npmjs.org or nuget.internal:8443")).ToList();
    }

    static decimal Cpu(ProviderContext c) =>
        decimal.TryParse(c.Setting("cpu") ?? "2", NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var cpu)
            ? cpu
            : throw new InvalidOperationException($"providers.{c.Instance.Type}.instances.{c.Instance.Name}.cpu must be a number of CPUs, such as 2 or 1.5");
}
