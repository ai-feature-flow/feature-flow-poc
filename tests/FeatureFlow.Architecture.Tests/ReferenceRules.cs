namespace FeatureFlow.Architecture.Tests;

/// <summary>
/// The reference rules of docs/11 section 2.3. A project not named here is a violation, so a new
/// project must be placed in the table before it builds green.
/// </summary>
public static class ReferenceRules
{
    /// <summary>The pure core. Each may reference only those before it.</summary>
    public static readonly IReadOnlyList<string> Core =
    [
        "FeatureFlow.Model",
        "FeatureFlow.Expressions",
        "FeatureFlow.Library",
        "FeatureFlow.Validation",
        "FeatureFlow.Interpreter",
    ];

    public static readonly IReadOnlyList<string> Providers =
    [
        Abstractions,
        Shared,
        "FeatureFlow.Providers.Contracts",
        "FeatureFlow.Providers.Local",
        "FeatureFlow.Providers.Git",
        "FeatureFlow.Providers.GitHub",
        "FeatureFlow.Providers.Docker",
        "FeatureFlow.Providers.ClaudeCode",
        "FeatureFlow.Providers.CopilotCli",
        "FeatureFlow.Providers.StdValidators",
        "FeatureFlow.Providers.Slack",
        "FeatureFlow.Providers.Jira",
        "FeatureFlow.Providers.Postgres",
        "FeatureFlow.Providers.S3",
        "FeatureFlow.Providers.Kubernetes",
        TestDoubles,
    ];

    /// <summary>The test doubles (docs/06 section 3): hosts and tests may reference them, no <c>src/</c> project may.</summary>
    public const string TestDoubles = "FeatureFlow.Providers.Testing";

    /// <summary>The standard providers in one list (docs/06 section 4): it may reference provider projects and Abstractions only.</summary>
    public const string Standard = "FeatureFlow.Providers.Standard";

    /// <summary>The Temporal side: the core, provider interfaces and Temporal.</summary>
    public static readonly IReadOnlyList<string> Engine =
    [
        "FeatureFlow.Engine",
        "FeatureFlow.Engine.Agent",
        "FeatureFlow.Api",
    ];

    /// <summary>The API's request and response records, shared by the API and the CLI: no project or package references (LOG 388).</summary>
    public const string ApiContracts = "FeatureFlow.Api.Contracts";

    public static readonly IReadOnlyList<string> Hosts =
    [
        "FeatureFlow.Host.Api",
        "FeatureFlow.Host.OrchestrationWorker",
        "FeatureFlow.Host.AgentWorker",
    ];

    /// <summary>
    /// The re-drive runner. Re-drive runs the core without Temporal (LOG 66), so it may reference only the core.
    /// Section 2.3 gives it no rule; this one is an implementation choice of M2 (docs/build/m2-results.md).
    /// </summary>
    public static readonly IReadOnlyList<string> ReDrive =
    [
        "FeatureFlow.Testing.Workflows",
    ];

    /// <summary>Projects section 2.3 lists without a reference rule.</summary>
    public static readonly IReadOnlyList<string> Unconstrained =
    [
        "FeatureFlow.SandboxClient",
        "FeatureFlow.Hosting",
        "FeatureFlow.Cli",
    ];

    public static IEnumerable<string> AllProjects => Core.Concat(Providers).Append(Standard).Concat(Engine).Append(ApiContracts).Concat(Hosts).Concat(ReDrive).Concat(Unconstrained);

    /// <summary>The provider interfaces and records: the one provider package the engine references.</summary>
    public const string Abstractions = "FeatureFlow.Providers.Abstractions";

    /// <summary>The base classes providers may share (docs/06 section 4): only provider projects reference it, never the engine.</summary>
    public const string Shared = "FeatureFlow.Providers.Shared";

    public static IEnumerable<string> Violations(string project, IEnumerable<string> projectReferences, IEnumerable<string> packageReferences)
    {
        var projects = projectReferences.ToList();
        var packages = packageReferences.ToList();

        if (Core.Contains(project))
        {
            var allowed = Core.Take(Core.IndexOf(project)).ToHashSet();
            foreach (var reference in projects.Where(r => !allowed.Contains(r)))
                yield return $"{project} references {reference}: the core may reference only core projects before it";
            foreach (var package in packages.Where(IsTemporal))
                yield return $"{project} references package {package}: the core has no Temporal reference";
        }
        else if (Providers.Contains(project))
        {
            string[] allowed = project switch
            {
                Abstractions => ["FeatureFlow.Model"],
                Shared => [Abstractions, "FeatureFlow.Model"],
                _ => [Abstractions, Shared, "FeatureFlow.Model"],
            };
            foreach (var reference in projects.Where(r => !allowed.Contains(r)))
                yield return $"{project} references {reference}: it may reference only {string.Join(", ", allowed)}";
        }
        else if (project == Standard)
        {
            var allowed = Providers.Except(["FeatureFlow.Providers.Contracts", Shared, TestDoubles]).ToHashSet();
            foreach (var reference in projects.Where(r => !allowed.Contains(r)))
                yield return $"{project} references {reference}: the standard providers may reference only provider projects and Providers.Abstractions";
        }
        else if (Engine.Contains(project))
        {
            var allowed = Core.Append(Abstractions).ToHashSet();
            if (project == "FeatureFlow.Api")
                allowed.Add(ApiContracts);
            foreach (var reference in projects.Where(r => !allowed.Contains(r)))
                yield return $"{project} references {reference}: it may reference only the core, Providers.Abstractions and Temporal";
        }
        else if (project == ApiContracts)
        {
            foreach (var reference in projects)
                yield return $"{project} references {reference}: the API's records reference nothing, so the CLI and clients share them without the engine";
            foreach (var package in packages)
                yield return $"{project} references package {package}: the API's records reference nothing (no ASP.NET, no Temporal)";
        }
        else if (ReDrive.Contains(project))
        {
            foreach (var reference in projects.Where(r => !Core.Contains(r)))
                yield return $"{project} references {reference}: re-drive may reference only the core";
            foreach (var package in packages.Where(IsTemporal))
                yield return $"{project} references package {package}: re-drive runs without Temporal (LOG 66)";
        }
        else if (Hosts.Contains(project))
        {
            string[] allowed = ["FeatureFlow.Hosting", Standard, TestDoubles];
            foreach (var reference in projects.Where(r => !allowed.Contains(r)))
                yield return $"{project} references {reference}: a host may reference only Hosting, Providers.Standard and Providers.Testing";
        }
        else if (!Unconstrained.Contains(project))
        {
            yield return $"{project} is not in the reference rule table";
        }
    }

    static bool IsTemporal(string package) =>
        package.Equals("Temporalio", StringComparison.OrdinalIgnoreCase)
        || package.StartsWith("Temporalio.", StringComparison.OrdinalIgnoreCase);

    static int IndexOf(this IReadOnlyList<string> list, string item) => list.ToList().IndexOf(item);
}
