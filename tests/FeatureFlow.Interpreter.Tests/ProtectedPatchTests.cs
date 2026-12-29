using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Interpreter.Tests;

/// <summary>
/// A patch to protected content (docs/05 section 6.2) needs <c>amend_protected</c> from a person and an approval from an agent, whether
/// the step it touches is marked itself or only inside something marked.
/// </summary>
public class ProtectedPatchTests
{
    /// <summary>
    /// An unmarked parallel with a protected check nested in it, then a protected parallel, chain and fragment, whose own steps
    /// (but the fragment's, which the loader marks) are unmarked.
    /// </summary>
    const string Fenced = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: fenced, level: ticket }
        defaults:
          routes:
            by_class: { failure: { escalate: true }, blocked: { escalate: true } }
        steps:
          - id: plan
            agent:
              role: std:roles/planner
              task: std:tasks/repair_failures
              planning: { targets: [self] }
            outcomes: { planned: success, blocked: blocked }
          - id: fan
            parallel:
              branches:
                - { id: a, action: test.run }
                - id: inner
                  parallel:
                    branches:
                      - { id: check, protected: true, action: artifact.validate }
                      - { id: b, action: test.run }
            routes: { completed: gates, any_failed: { escalate: true } }
          - id: gates
            protected: true
            parallel:
              branches:
                - { id: c, action: test.run }
                - id: nested
                  parallel:
                    branches:
                      - { id: d, action: test.run }
                      - { id: e, action: test.run }
            routes: { completed: each, any_failed: { escalate: true } }
          - id: each
            protected: true
            for_each:
              items: [unit, e2e]
              mode: chain
              step:
                - { id: run, action: test.run }
                - { id: scan, action: analysis.run }
            routes: { completed: base, any_failed: { escalate: true } }
          - id: base
            use: std:fragments/baseline
            protected: true
            routes: { done: ship }
          - id: ship
            action: artifact.import
          - id: tidy
            action: test.run
            routes: { passed: { end: completed } }
        """;

    /// <summary>A planner inside a protected chain, before an unmarked check.</summary>
    const string Within = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: within, level: ticket }
        defaults:
          routes:
            by_class: { failure: { escalate: true }, blocked: { escalate: true } }
        steps:
          - id: each
            protected: true
            for_each:
              items: [unit]
              mode: chain
              step:
                - id: plan
                  agent:
                    role: std:roles/planner
                    task: std:tasks/repair_failures
                    planning: { targets: [self] }
                  outcomes: { planned: success }
                - { id: check, action: artifact.validate }
                - { id: last, action: test.run }
            routes: { completed: ship, any_failed: { escalate: true } }
          - id: ship
            action: artifact.import
            routes: { imported: { end: completed } }
        """;

    static readonly Probe Lib = new("protected-patches", ("fenced", Fenced), ("within", Within));

    const string Limits = "field: limits, value: { attempts: 1 }";

    /// <summary>Patches that touch protected content, and the reason given.</summary>
    public static TheoryData<string, string> Touching => new()
    {
        // An unmarked step in a protected parallel, in a parallel nested in it, and in a protected chain; a fragment's step.
        { $"{{ op: set, target: c, {Limits} }}", "set touches protected step c" },
        { $"{{ op: set, target: d, {Limits} }}", "set touches protected step d" },
        { $"{{ op: set, target: each_0.scan, {Limits} }}", "set touches protected step each_0.scan" },
        { $"{{ op: set, target: base.analysis, {Limits} }}", "set touches protected step base.analysis" },
        // Every other operation on an unmarked step inside.
        { "{ op: replace, target: c, step: { id: c, action: analysis.run } }", "replace touches protected step c" },
        { "{ op: replace, target: c, step: { id: c2, action: analysis.run } }", "replace touches protected step c" },
        { "{ op: remove, target: each_0.scan }", "remove touches protected step each_0.scan" },
        { "{ op: set, target: each_0.run, field: routes.failed, value: scan }", "set touches protected step each_0.run" },
        { "{ op: insert, after: each_0.run, step: { id: more, action: test.run } }", "insert touches protected step each_0.run" },
        { "{ op: insert, before: each_0.scan, step: { id: more, action: test.run } }", "adds each_0.more inside protected content" },
        { "{ op: chain, target: each_0.run, on_other: scan, step: { id: more, action: test.run } }", "chain touches protected step each_0.run" },
        { "{ op: add_branch, target: nested, step: { id: f, action: test.run } }", "add_branch touches protected step nested" },
        { "{ op: remove_branch, target: nested, branch: d }", "remove_branch touches protected step nested" },
        // The container itself.
        { "{ op: set, target: gates, field: routes.any_failed, value: ship }", "set touches protected step gates" },
        { "{ op: remove_branch, target: gates, branch: c }", "remove_branch touches protected step gates" },
        // An unmarked container that takes a protected step with it, or a branch that does.
        { "{ op: remove, target: fan }\n{ op: set, target: plan, field: routes.planned, value: gates }", "removes protected step check" },
        { "{ op: remove_branch, target: fan, branch: inner }", "removes protected step check" },
        { "{ op: remove_branch, target: inner, branch: check }", "removes protected step check" },
        { "{ op: insert, before: check, step: { id: first, action: test.run } }\n{ op: remove_branch, target: inner, branch: first }",
            "removes protected step check" },
        // The same id put back does not hide it.
        { "{ op: remove_branch, target: inner, branch: check }\n{ op: add_branch, target: inner, step: { id: check, protected: true, action: test.run } }",
            "removes protected step check" },
        // A step moved inside is added there, though the plan had its id.
        { "{ op: remove, target: tidy }\n{ op: set, target: ship, field: routes.imported, value: { end: completed } }\n"
            + "{ op: insert, before: c, step: { id: tidy, action: test.run } }", "adds tidy inside protected content" },
        { "{ op: remove_branch, target: fan, branch: a }\n{ op: add_branch, target: gates, step: { id: a, action: test.run } }",
            "adds a inside protected content" },
    };

    /// <summary>Patches beside protected content, which touch none of it.</summary>
    public static TheoryData<string> Beside => new()
    {
        $"{{ op: set, target: a, {Limits} }}",
        $"{{ op: set, target: b, {Limits} }}",
        "{ op: replace, target: ship, step: { id: ship, action: artifact.import } }",
        "{ op: remove, target: tidy }\n{ op: set, target: ship, field: routes.imported, value: { end: completed } }",
        "{ op: add_branch, target: fan, step: { id: f, action: test.run } }",
        "{ op: remove_branch, target: fan, branch: a }",
        "{ op: remove_branch, target: inner, branch: b }",
        "{ op: insert, before: gates, step: { id: more, action: test.run } }",
        "{ op: insert, after: ship, step: { id: more, action: test.run } }",
    };

    static RunCore Started(string template = "fenced")
    {
        var core = Lib.Start(template, new RunOptions { AutonomousLevels = ["ticket"] });
        core.Advance();
        return core;
    }

    static PatchDocument Patch(string changes, string by)
    {
        var d = new DiagnosticBag();
        var patch = PatchReader.Read(YamlText.Parse($$"""
            api_version: feature-flow/v1
            kind: patch
            metadata: { reason: test, proposed_by: {{by}} }
            base_revision: 1
            changes:
            {{string.Join('\n', changes.Split('\n').Select(c => "  - " + c))}}
            """, "patch.yaml", d)!, d);
        Assert.True(patch is not null && !d.HasErrors, string.Join("\n", d));
        return patch!;
    }

    static PatchResult ByPerson(string changes, bool mayTouchProtected) =>
        Started().Apply(new PatchProposed(Patch(changes, "{ type: human }"), new Proposer("human", null), mayTouchProtected)).Patch!;

    static PatchResult ByAgent(string changes)
    {
        var resumeAt = changes.StartsWith("{ op: remove, target: fan }", StringComparison.Ordinal) ? "gates" : "fan";
        return Started().Apply(new StepCompleted("plan", "planned",
            Patch: Patch(changes, "{ type: agent, step_id: plan }") with { ResumeAt = resumeAt })).Patch!;
    }

    static string Messages(PatchResult result) => string.Join("\n", result.Diagnostics.Select(d => d.Message));

    [Theory]
    [MemberData(nameof(Touching))]
    public void A_persons_patch_to_protected_content_needs_amend_protected(string changes, string reason)
    {
        var refused = ByPerson(changes, mayTouchProtected: false);
        var applied = ByPerson(changes, mayTouchProtected: true);

        Assert.True(applied.Status == PatchStatus.Applied, Messages(applied));
        Assert.Equal(PatchStatus.Rejected, refused.Status);
        Assert.Equal([Checks.PatchProtected], refused.BlockingChecks);
        Assert.Contains($"{reason}: a person's patch to protected content needs amend_protected", refused.Diagnostics.Select(d => d.Message));
    }

    [Theory]
    [MemberData(nameof(Touching))]
    public void An_agents_patch_to_protected_content_waits_for_a_person(string changes, string reason)
    {
        var result = ByAgent(changes);

        Assert.True(result.Status == PatchStatus.Pending, $"{result.Status}: {Messages(result)}");
        Assert.Contains(reason, result.Diagnostics.Select(d => d.Message));
    }

    [Theory]
    [MemberData(nameof(Beside))]
    public void A_patch_beside_protected_content_applies(string changes)
    {
        var person = ByPerson(changes, mayTouchProtected: false);
        var agent = ByAgent(changes);

        Assert.True(person.Status == PatchStatus.Applied, Messages(person));
        Assert.True(agent.Status == PatchStatus.Applied, Messages(agent));
    }

    /// <summary>An agent inside protected content does not pass over the next step in it by where its patch resumes.</summary>
    [Theory]
    [InlineData("each_0.last", PatchStatus.Pending)]
    [InlineData("each_0.check", PatchStatus.Applied)]
    public void A_patch_that_leaves_a_step_inside_protected_content_unrun_waits_for_a_person(string resumeAt, PatchStatus expected)
    {
        var patch = Patch($"{{ op: set, target: ship, {Limits} }}", "{ type: agent, step_id: each_0.plan }") with { ResumeAt = resumeAt };

        var result = Started("within").Apply(new StepCompleted("each_0.plan", "planned", Patch: patch)).Patch!;

        Assert.True(expected == result.Status, $"{result.Status}: {Messages(result)}");
        if (expected == PatchStatus.Pending)
            Assert.Equal("leaves protected step each_0.check unrun", Messages(result));
    }

    /// <summary>What the console offers a person at a step agrees with what the patch path then does.</summary>
    [Fact]
    public void Steering_refuses_an_amend_of_a_step_inside_protected_content_without_amend_protected()
    {
        string? Amend(string step, params string[] variants) =>
            Started().Steering(variants).Steps.Single(s => s.StepId == step).Refused.GetValueOrDefault(Overrides.Amend);

        Assert.Contains("needs amend_protected", Amend("d"));
        Assert.Null(Amend("d", Overrides.AmendProtected));
        Assert.Null(Amend("a"));
    }

    /// <summary>A replacement cannot take the flag off: the step that replaces a protected one is protected.</summary>
    [Fact]
    public void A_replacement_of_a_protected_step_stays_protected()
    {
        var core = Started();
        var patch = Patch("{ op: replace, target: check, step: { id: check, protected: false, action: test.run } }", "{ type: human }");

        Assert.Equal(PatchStatus.Applied, core.Apply(new PatchProposed(patch, new Proposer("human", null))).Patch!.Status);
        Assert.True(core.StepById("check")!.Protected);
    }
}
