using FeatureFlow.Model;
using FeatureFlow.Model.Yaml;
using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Providers.Docker.Tests;

/// <summary>The limits a container is created with, from the instance's settings as the installation file gives them (docs/07 section 2).</summary>
public sealed class DockerSandboxLimitsTests
{
    const string Image = DockerSandboxContractTests.Image;

    static IProvider Create(string settings) => DockerProviders.Factories.Single().Create(
        new ProviderContext(new ProviderInstanceConfig("sandbox", "docker", "docker", (YMap)YamlWriter.Read(settings, "settings")), ".", _ => null));

    /// <summary>More CPUs than any host has are accepted, so the default works on a machine with one.</summary>
    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("", "cpu 200000/100000, memory 4294967296, with swap 4294967296, pids 2048")]
    [InlineData(", cpu: 1.5, memory: 512m, pids: 300", "cpu 150000/100000, memory 536870912, with swap 536870912, pids 300")]
    [InlineData(", cpu: 5000", "cpu 500000000/100000, memory 4294967296, with swap 4294967296, pids 2048")]
    public async Task A_new_container_has_the_installations_limits(string settings, string limits)
    {
        var ct = TestContext.Current.CancellationToken;
        await DockerImage.EnsureAsync(Image);
        var sandboxes = (ISandboxProvider)Create($$"""{ image: "{{Image}}"{{settings}} }""");
        var key = "limits/" + Guid.NewGuid().ToString("N");
        try
        {
            var sandbox = (await sandboxes.CreateAsync(new SandboxSpec(key, "/ff/home", new Dictionary<string, string>(), []), ct)).Unwrap();

            var inspect = (await new DockerCli().RunAsync(["inspect", "--format",
                "{{with .HostConfig}}cpu {{.CpuQuota}}/{{.CpuPeriod}}, memory {{.Memory}}, with swap {{.MemorySwap}}, pids {{.PidsLimit}}{{end}}", sandbox.Id], ct)).Unwrap();
            Assert.Equal(limits, inspect.Text.Trim());
        }
        finally
        {
            await sandboxes.DisposeAsync(new SandboxHandle(DockerSandbox.NameOf(key), "docker"), CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("two")]
    [InlineData("500m")]
    [InlineData("-1")]
    public void A_cpu_limit_that_is_not_a_number_of_CPUs_is_refused(string cpu) =>
        Assert.StartsWith("providers.sandbox.instances.docker.cpu must be a number of CPUs",
            Assert.Throws<InvalidOperationException>(() => Create($$"""{ image: base:1, cpu: "{{cpu}}" }""")).Message, StringComparison.Ordinal);
}
