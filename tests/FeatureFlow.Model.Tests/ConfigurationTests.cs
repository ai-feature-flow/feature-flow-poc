using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Model.Tests;

/// <summary>The installation and organisation readers (docs/07), and the writer that carries values and patches through Temporal.</summary>
public class ConfigurationTests
{
    const string Installation = """
        api_version: feature-flow/v1
        kind: installation
        temporal: { address: "localhost:7833", task_queue: ff-orchestration, continue_as_new_events: 400 }
        providers:
          record_store: { default: sqlite, instances: { sqlite: { path: records.db } } }
          agent_runtime: { default: claude, dry_run: recording, instances: { claude: { provider: claude_code, model: sonnet }, recording: { folder: rec } } }
        api:
          auth: { mode: local_token, token_ref: secrets/api_token, actor: dev, roles: [approver] }
        defaults:
          limits: { attempts: 4 }
        """;

    [Fact]
    public void An_installation_reads_its_providers_and_defaults()
    {
        var d = new DiagnosticBag();
        var config = ConfigurationReader.ReadInstallation(Installation, "installation.yaml", d)!;
        Assert.Empty(d);
        Assert.Equal(("localhost:7833", "ff-orchestration", 400L, 4L), (config.TemporalAddress, config.TaskQueue, config.ContinueAsNewEvents, config.DefaultAttempts));
        var runtime = config.Providers["agent_runtime"];
        Assert.Equal(("claude", "recording"), (runtime.Default, runtime.DryRun));
        Assert.Equal("sonnet", runtime.Instances["claude"].Settings["model"].ScalarText());
        Assert.Equal("dev", config.ApiAuth.Actor);
        Assert.Equal(["approver"], config.ApiAuth.Roles);
    }

    [Fact]
    public void An_installation_reads_the_agent_worker_s_endpoint()
    {
        var d = new DiagnosticBag();
        var config = ConfigurationReader.ReadInstallation(Installation.Replace("defaults:", """
            agent_worker:
              listen: "http://0.0.0.0:8490"
              urls: ["http://host.docker.internal:8490", "http://host.docker.internal:8491"]
              token_key_ref: secrets/step_token_key
              sandbox_client: bin/ff-sandbox
            defaults:
            """, StringComparison.Ordinal), "/etc/ff/installation.yaml", d)!;
        Assert.Empty(d);
        var worker = config.AgentWorker!;
        Assert.Equal(2, worker.Urls.Count);
        // LOG 91: the commit interval is a fixed default, not a setting.
        Assert.Equal(("secrets/step_token_key", TimeSpan.FromSeconds(30)), (worker.TokenKeyRef, worker.CommitInterval));
        Assert.Equal(Path.GetFullPath("/etc/ff/bin/ff-sandbox"), worker.SandboxClient);
    }

    [Fact]
    public void An_installation_reads_where_traces_are_exported()
    {
        var d = new DiagnosticBag();
        var config = ConfigurationReader.ReadInstallation(Installation.Replace("defaults:", "observability: { otlp_endpoint: \"https://otel.example:4317\" }\ndefaults:",
            StringComparison.Ordinal), "installation.yaml", d)!;
        Assert.Empty(d);
        Assert.Equal("https://otel.example:4317", config.OtlpEndpoint);
        Assert.Null(ConfigurationReader.ReadInstallation(Installation, "installation.yaml", new DiagnosticBag())!.OtlpEndpoint);
    }

    [Fact]
    public void An_installation_reads_its_payload_codec()
    {
        var d = new DiagnosticBag();
        var config = ConfigurationReader.ReadInstallation(Installation.Replace("continue_as_new_events: 400 }",
            "continue_as_new_events: 400, payload_codec: { name: aes_gcm, key_ref: secrets/payload_key } }", StringComparison.Ordinal), "installation.yaml", d)!;
        Assert.Empty(d);
        Assert.Equal(new PayloadCodecConfig("aes_gcm", "secrets/payload_key"), config.PayloadCodec);
        Assert.Null(ConfigurationReader.ReadInstallation(Installation, "installation.yaml", new DiagnosticBag())!.PayloadCodec);
    }

    [Theory]
    [InlineData("continue_as_new_events: 400 }", "continue_as_new_events: 400, payload_codec: { name: rot13, key_ref: secrets/k } }", "rot13")]
    [InlineData("continue_as_new_events: 400 }", "continue_as_new_events: 400, payload_codec: { name: aes_gcm } }", "key_ref")]
    [InlineData("continue_as_new_events: 400 }", "continue_as_new_events: 400, payload_codec: { name: aes_gcm, key_ref: secrets/k, key: abc } }", "unknown key 'key'")]
    public void A_payload_codec_needs_a_known_name_and_a_key_reference(string old, string replacement, string message)
    {
        var d = new DiagnosticBag();
        ConfigurationReader.ReadInstallation(Installation.Replace(old, replacement, StringComparison.Ordinal), "installation.yaml", d);
        Assert.Contains(d, x => x.Blocks && x.Message.Contains(message, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("defaults:", "agent_worker: { listen: \"http://0.0.0.0:8490\", token_key_ref: secrets/k }\ndefaults:", "agent_worker.urls must list")]
    [InlineData("defaults:", "agent_worker: { listen: \"http://0.0.0.0:8490\", urls: [\"http://h:1\"] }\ndefaults:", "agent_worker.token_key_ref must name")]
    [InlineData("defaults:", "agent_worker: { commit_interval: 10s }\ndefaults:", "unknown key 'commit_interval'")]
    // F19 (LOG 339): toolsets are not in version 1.
    [InlineData("  record_store: { default: sqlite,", "  toolset: { instances: { jira: {} } }\n  record_store: { default: sqlite,", "providers.toolset is not supported in version 1; remove it")]
    // Issue 103: a session always hands off to the person's own agent tool, so there is no provider to choose.
    [InlineData("  record_store: { default: sqlite,", "  session_surface: { default: local, instances: { local: {} } }\n  record_store: { default: sqlite,", "providers.session_surface is no longer a setting: every session hands off to the person's own agent tool; remove it")]
    [InlineData("  record_store: { default: sqlite, instances: { sqlite: { path: records.db } } }", "  record_stor: { instances: { sqlite: {} } }", "unknown provider type 'record_stor'")]
    // F3: the action stand-in (LOG 81) is gone; every action runs through its handler.
    [InlineData("  record_store: { default: sqlite,", "  action_stand_in: { instances: { scripted: { script: s.yaml } } }\n  record_store: { default: sqlite,", "unknown provider type 'action_stand_in'")]
    [InlineData("  record_store: { default: sqlite,", "  record_store: { default: postgres,", "names instance 'postgres'")]
    [InlineData("defaults:", "workers: { mode: local }\ndefaults:", "workers is not supported in version 1")]
    [InlineData("defaults:", "observability: { otlp_endpoint: \"otel:4317\" }\ndefaults:", "observability.otlp_endpoint must be an http or https URL")]
    [InlineData("defaults:", "observability: {}\ndefaults:", "otlp_endpoint")]
    [InlineData("defaults:", "observability: { otlp_endpoint: \"http://otel:4317\", sampling: 0.5 }\ndefaults:", "unknown key 'sampling'")]
    [InlineData("  limits: { attempts: 4 }", "  limits: { attempts: 4, retries: 2 }", "unknown key 'retries'")]
    [InlineData("continue_as_new_events: 400", "continue_as_new_events: 50", "must be at least 100")]
    // L5 (LOG 263): api.base_url was read and discarded; it is now refused like any other unknown key.
    [InlineData("  auth: { mode: local_token,", "  base_url: https://ff.example\n  auth: { mode: local_token,", "unknown key 'base_url' in api")]
    public void An_installation_refuses_what_it_does_not_read(string old, string replacement, string message)
    {
        var d = new DiagnosticBag();
        ConfigurationReader.ReadInstallation(Installation.Replace(old, replacement, StringComparison.Ordinal), "installation.yaml", d);
        Assert.Contains(d, x => x.Blocks && x.Message.Contains(message, StringComparison.Ordinal));
    }

    /// <summary>
    /// L4: the reader knows no kind as a test double; composition refuses a development-only factory's instance outside
    /// <c>development: true</c> (<c>CompositionTests.Every_development_only_kind_is_refused_outside_development</c>).
    /// </summary>
    [Fact]
    public void The_reader_leaves_development_only_kinds_to_composition()
    {
        var d = new DiagnosticBag();
        var config = ConfigurationReader.ReadInstallation(Installation
            .Replace("recording: { folder: rec } } }", "recording: { folder: rec }, scripted: { script: s.yaml } } }", StringComparison.Ordinal)
            .Replace("  record_store: { default: sqlite,", "  code_host: { instances: { fake: {} } }\n  record_store: { default: sqlite,", StringComparison.Ordinal),
            "installation.yaml", d)!;
        Assert.Empty(d);
        Assert.False(config.Development);
        Assert.Equal("scripted", config.Providers["agent_runtime"].Instances["scripted"].Kind);
        Assert.True(ConfigurationReader.ReadInstallation(Installation.Replace("kind: installation\n", "kind: installation\ndevelopment: true\n", StringComparison.Ordinal),
            "installation.yaml", new DiagnosticBag())!.Development);
    }

    [Fact]
    public void An_organisation_reads_libraries_caps_and_approval_rules()
    {
        var d = new DiagnosticBag();
        var org = ConfigurationReader.ReadOrganisation("""
            api_version: feature-flow/v1
            kind: organisation
            name: acme
            libraries: [{ name: std, source: directory, path: ../library/std }]
            policy:
              approval:
                - { match: "*.merge_action", roles: [approver], min_count: 2, auto: { value: false, locked: true } }
                - { match: "*", roles: [approver], auto: true }
              attempts: { ceiling: { per_step: 5, per_run: 40 }, hard_ceiling: { per_step: 8, per_run: 60 } }
              planning: { allowed_roles: [planner] }
              merge: { require_checks: { value: true, locked: true }, require_tested: { value: true, locked: true } }
            """, "organisation.yaml", d)!;
        Assert.Empty(d);
        Assert.Equal((5L, 40L), (org.Policy.AttemptsPerStep, org.Policy.AttemptsPerRun));
        Assert.Equal((8L, 60L), (org.Policy.HardPerStep, org.Policy.HardPerRun));
        Assert.Equal(new Cap<bool>(false, true), org.Policy.RuleFor("delivery.merge_action")!.Auto);
        Assert.Equal(new Cap<bool>(true, false), org.Policy.RuleFor("ticket.spec_approval")!.Auto);
        Assert.Equal(new Cap<bool>(true, true), org.Policy.RequireChecks);
        Assert.Equal(new Cap<bool>(true, true), org.Policy.RequireTested);
        Assert.Equal(["planner"], org.Policy.AllowedRoles);
    }

    [Theory]
    [InlineData("budgets: { max_work_items: { ceiling: 30 } }", 30L, null)]
    [InlineData("budgets: { max_work_items: { ceiling: 0 } }", null, "needs a ceiling of at least 1")]
    [InlineData("budgets: { max_work_items: {} }", null, "needs a ceiling of at least 1")]
    [InlineData("budgets: { max_work_items: { ceiling: 3, locked: false } }", null, "unknown key 'locked'")]
    public void The_work_item_ceiling_is_read_from_policy_budgets(string budgets, long? ceiling, string? error)
    {
        var d = new DiagnosticBag();
        var org = ConfigurationReader.ReadOrganisation($$"""
            api_version: feature-flow/v1
            kind: organisation
            name: acme
            libraries: [{ name: std, source: directory, path: ../library/std }]
            policy:
              {{budgets}}
            """, "organisation.yaml", d);
        if (error is null)
        {
            Assert.Empty(d);
            Assert.Equal(ceiling, org!.Policy.MaxWorkItems);
        }
        else
            Assert.Contains(d, x => x.Blocks && x.Message.Contains(error, StringComparison.Ordinal));
    }

    [Fact]
    public void A_written_node_reads_back_with_the_same_meaning()
    {
        var d = new DiagnosticBag();
        var node = YamlText.Parse("""
            { a: 1, b: "1", c: true, d: "true", e: ~, f: [x, "y: z", 2.5], g: { "h\"i": 'quote "it"' }, j: "" }
            """, "t", d)!;
        var again = YamlWriter.Read(YamlWriter.Write(node));
        Assert.Equal(node.ToPlain() is Dictionary<string, object?> m ? Flatten(m) : "", again.ToPlain() is Dictionary<string, object?> n ? Flatten(n) : "");
        Assert.Equal(1L, ((YMap)again)["a"]!.ToPlain());
        Assert.Equal("1", ((YMap)again)["b"]!.ToPlain());
        Assert.Equal("true", ((YMap)again)["d"]!.ToPlain());
    }

    static string Flatten(object? value) => value switch
    {
        Dictionary<string, object?> m => "{" + string.Join(",", m.Select(kv => kv.Key + ":" + Flatten(kv.Value))) + "}",
        List<object?> l => "[" + string.Join(",", l.Select(Flatten)) + "]",
        null => "null",
        _ => value.GetType().Name + ":" + value,
    };

    /// <summary>F11: a patch, the one way an agent changes a plan, has nowhere to put a budget, so an agent cannot raise its tree's limit.</summary>
    [Theory]
    [InlineData("budget: { max_work_items: 50 }\nchanges: []", "budget")]
    [InlineData("changes: [{ op: set, target: build, field: budget, value: { max_work_items: 50 } }]", "budget")]
    public void A_patch_that_changes_the_work_item_budget_does_not_read(string rest, string named)
    {
        var d = new DiagnosticBag();
        PatchReader.Read(YamlText.Parse($"api_version: feature-flow/v1\nkind: patch\nmetadata: {{ proposed_by: {{ type: agent, step_id: plan }} }}\nbase_revision: 1\n{rest}", "p", d)!, d);
        Assert.Contains(d, x => x.Blocks && x.Message.Contains(named, StringComparison.Ordinal));
    }

    [Fact]
    public void A_written_patch_reads_back_as_the_same_patch()
    {
        var d = new DiagnosticBag();
        var patch = PatchReader.Read(YamlText.Parse("""
            api_version: feature-flow/v1
            kind: patch
            metadata: { proposed_by: { type: agent, step_id: plan }, reason: "two \"repos\"" }
            base_revision: 3
            resume_at: build
            changes:
              - { op: insert, after: plan, step: { id: extra, action: test.run, with: { tier_tags: [unit] } } }
              - { op: set, target: build, field: routes.passed, value: { end: completed } }
              - { op: chain, target: build, on_other: report, step: { id: more, action: artifact.compose } }
              - { op: remove_branch, target: lanes, branch: lanes_0 }
            """, "p", d)!, d)!;
        Assert.Empty(d);
        var again = PatchReader.ReadWritten(PatchReader.Write(patch));
        Assert.Equal(PatchReader.Write(patch), PatchReader.Write(again));
        Assert.Equal((patch.BaseRevision, patch.ResumeAt, patch.Reason, patch.ProposedBy), (again.BaseRevision, again.ResumeAt, again.Reason, again.ProposedBy));
        Assert.Equal(patch.Changes.Select(c => (c.Op, c.Target, c.Position, c.Field, c.OnOther, c.Branch)), again.Changes.Select(c => (c.Op, c.Target, c.Position, c.Field, c.OnOther, c.Branch)));
    }
}
