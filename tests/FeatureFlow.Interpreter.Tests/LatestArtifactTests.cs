using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Interpreter.Tests;

/// <summary>
/// Which of several artifacts of a name a step reads (docs/03 section 7.2): the newest in the step's own scope, else the newest
/// in the run, whatever the producing steps are called (issue 67).
/// </summary>
public class LatestArtifactTests
{
    /// <summary>Two steps produce the same name, the later-running one first by step id (<c>a_repair</c> before <c>z_fix</c>).</summary>
    const string Order = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: order, level: ticket }
        artifact_types: [std:artifact_types/delivery_plan]
        defaults:
          routes:
            by_class: { failure: { escalate: true }, blocked: { escalate: true } }
        steps:
          - id: z_fix
            agent: { role: std:roles/planner, task: std:tasks/repair_failures }
            outcomes: { done: success, blocked: blocked }
            produces: [{ name: claims, type: std:artifact_types/delivery_plan }]
            routes: { done: a_repair }
            limits: { attempts: 9 }
          - id: a_repair
            consumes: [{ name: claims }]
            agent: { role: std:roles/planner, task: std:tasks/repair_failures }
            outcomes: { done: success, noted: success, blocked: blocked }
            produces:
              done: [{ name: claims, type: std:artifact_types/delivery_plan }]
              noted: [{ name: claims, type: std:artifact_types/delivery_plan }, { name: notes, type: std:artifact_types/delivery_plan }]
            routes: { done: read, noted: read }
            limits: { attempts: 9 }
          - id: read
            agent: { role: std:roles/planner, task: std:tasks/repair_failures }
            consumes: [{ name: claims }, { name: claims, from: previous, optional: true }]
            outcomes: { done: success, blocked: blocked }
            routes: { done: { end: completed }, blocked: z_fix }
            limits: { attempts: 9 }
        """;

    /// <summary>Two parallel branches, each producing and then reading the same name.</summary>
    const string Branches = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: branches, level: ticket }
        artifact_types: [std:artifact_types/delivery_plan]
        defaults:
          routes:
            by_class: { failure: { escalate: true }, blocked: { escalate: true } }
        steps:
          - id: side
            for_each:
              items: { expr: "run.repositories" }
              mode: parallel
              step:
                - id: write
                  agent: { role: std:roles/planner, task: std:tasks/repair_failures }
                  outcomes: { done: success, blocked: blocked }
                  produces: [{ name: claims, type: std:artifact_types/delivery_plan }]
                - id: read
                  agent: { role: std:roles/planner, task: std:tasks/repair_failures }
                  consumes: [{ name: claims }]
                  outcomes: { done: success, blocked: blocked }
            routes:
              completed: { end: completed }
              any_failed: { escalate: true }
        """;

    static readonly Probe Lib = new("latest-artifact", ("order", Order), ("branches", Branches));

    static void Report(RunCore core, string stepId, string outcome, params (string Name, string Reference)[] artifacts)
    {
        var result = core.Apply(new StepCompleted(stepId, outcome, RunCore.ZeroOutputs(core.StepById(stepId)!),
            artifacts.ToDictionary(a => a.Name, a => a.Reference)));
        Assert.True(result.Accepted, string.Join("; ", result.Errors));
        core.Advance();
    }

    static string? Read(RunCore core, string stepId, string key) => core.Consumed(stepId).Single(c => c.Key == key).Reference;

    /// <summary>The artifact of a name an engine action at a step would read: the one of lowest rank.</summary>
    static string? ForAction(RunCore core, string stepId, string name) => core.ScopeFacts(stepId).Artifacts.Where(a => a.Name == name).MinBy(a => a.Rank)?.Reference;

    [Fact]
    public void The_newest_artifact_is_read_whatever_its_step_is_called_and_as_previous_and_after_a_hand_over()
    {
        var core = Lib.Start("order");
        core.Advance();
        Report(core, "z_fix", "done", ("claims", "sha256:fix-1"));
        Report(core, "a_repair", "done", ("claims", "sha256:repair-1"));
        Assert.Equal("sha256:repair-1", Read(core, "read", "claims"));
        Assert.Equal("sha256:repair-1", ForAction(core, "read", "claims"));

        // Back round: the fix is now the newer of the two, so it wins over the repair still held.
        Report(core, "read", "blocked");
        Report(core, "z_fix", "done", ("claims", "sha256:fix-2"));
        Assert.Equal("sha256:fix-2", Read(core, "a_repair", "claims"));
        Assert.Equal("sha256:fix-2", ForAction(core, "read", "claims"));
        // Of the executions before the current ones, a_repair's first is the newer of it and z_fix's first.
        Assert.Equal("sha256:repair-1", Read(core, "read", "previous/claims"));

        var resumed = RunCore.Resume(Lib.Libraries, Probe.Ref("order"), core.Snapshot());
        Assert.Equal("sha256:repair-1", Read(resumed, "read", "previous/claims"));
        Report(resumed, "a_repair", "done", ("claims", "sha256:repair-2"));
        Assert.Equal("sha256:repair-2", Read(resumed, "read", "claims"));
    }

    [Fact]
    public void A_pre_submit_check_sees_the_artifacts_as_the_step_will_however_the_session_listed_them()
    {
        // The two views must be equal: a check and the step's own run are compared by a digest of them (docs/09 section 4.2).
        var core = Lib.Start("order");
        core.Advance();
        Report(core, "z_fix", "done", ("claims", "sha256:fix-1"));
        var submitted = new Dictionary<string, string> { ["notes"] = "sha256:notes", ["claims"] = "sha256:repair-1" };
        var checkedView = core.ScopeFacts("read", ("a_repair", submitted)).Artifacts;

        Report(core, "a_repair", "noted", ("notes", "sha256:notes"), ("claims", "sha256:repair-1"));

        Assert.Equal(core.ScopeFacts("read").Artifacts, checkedView);
    }

    [Theory]
    [InlineData("side_0", "side_1")]
    [InlineData("side_1", "side_0")]
    public void A_parallel_branch_reads_its_own_branchs_artifact_even_when_a_sibling_produced_later(string first, string second)
    {
        var core = Lib.Start("branches", run: Probe.Run("acme/api", "acme/web"));
        core.Advance();
        Report(core, $"{first}.write", "done", ("claims", $"sha256:{first}"));
        Report(core, $"{second}.write", "done", ("claims", $"sha256:{second}"));
        Assert.Equal($"sha256:{first}", Read(core, $"{first}.read", "claims"));
        Assert.Equal($"sha256:{second}", Read(core, $"{second}.read", "claims"));
    }

    /// <summary>
    /// std's ticket flow, with a repair (the engine's tests fail) and a fix (a review finding) in either order: each review pass
    /// reads the claims of whichever of <c>implement</c>, <c>verify.repair</c> and <c>verify.fix.fix</c> ran last.
    /// </summary>
    [Theory]
    [InlineData(new[] { false, true, true }, new[] { "verify.repair", "verify.fix.fix" })]
    [InlineData(new[] { true, false, true }, new[] { "implement", "verify.repair" })]
    public void Every_reviewer_reads_the_claims_of_the_step_that_last_produced_them(bool[] testsPass, string[] claimsPerPass)
    {
        var findings = new OneFinding();
        var run = new RunInfo("run-1", ["acme/api"], new Dictionary<string, YNode> { ["ticket_id"] = YamlWriter.Read("FF-1", "params.ticket_id") });
        var (core, diagnostics) = RunCore.Start(Lib.Libraries, new LibraryReference("std", "templates", "ticket_delivery"), run, findings: findings);
        Assert.True(core is not null, string.Join("\n", diagnostics));

        var tests = new Queue<bool>(testsPass);
        var read = new List<(string Reviewer, string? Claims)>();
        var driver = new Driver(core!)
        {
            Respond = (id, execution) =>
            {
                var step = core!.StepById(id)!;
                if (id == "approve_spec")
                    return new DecisionAnswered(id, "approved");
                if (id.EndsWith(".assess", StringComparison.Ordinal))
                {
                    read.Add((id, Read(core, id, "implementation_claims")));
                    if (read.Count == 10)
                        return null;
                }

                // Each branch's recorder reads its own reviewer's report.
                if (id.EndsWith(".record", StringComparison.Ordinal))
                    Assert.StartsWith($"sha256:{id[..^".record".Length]}.assess-", ForAction(core, id, "findings_report"));
                if (id == "verify.fix.fix")
                    findings.Open = false;
                var outcome = id == "verify.tests" && !tests.Dequeue() ? "failed"
                    : step.Outcomes().First(o => o.Class == OutcomeClass.Success).Name;
                var outputs = RunCore.ZeroOutputs(step);
                if (id == "verify.fix.fix")
                    outputs["commits"] = 1L;
                var artifacts = step.Produces.Where(p => p.Outcome is null || p.Outcome == outcome)
                    .ToDictionary(p => p.Name, p => $"sha256:{id}-{execution}-{p.Name}");
                return new StepCompleted(id, outcome, outputs, artifacts);
            },
        };
        driver.Run();

        // Five angles, two passes.
        Assert.Equal(10, read.Count);
        for (var pass = 0; pass < 2; pass++)
            Assert.All(read.Skip(pass * 5).Take(5), r => Assert.Equal($"sha256:{claimsPerPass[pass]}-1-implementation_claims", r.Claims));
    }

    /// <summary>One open, blocking finding until the fixer runs.</summary>
    sealed class OneFinding : IFindingsSource
    {
        public bool Open { get; set; } = true;

        public long Read(string name) => Open && name is "open" or "open_blocking" ? 1 : 0;
    }
}
