using System.Text.Json;
using FeatureFlow.Interpreter;
using FeatureFlow.Interpreter.Wire;

namespace FeatureFlow.Interpreter.Tests;

/// <summary>A decision answered by a session's submission holds the artifacts its outcome promises, exactly (docs/04 section 4.4).</summary>
public class SessionAnswerTests
{
    const string Template = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: session, level: project }
        artifact_types: [std:artifact_types/requirements]
        steps:
          - id: define
            decision:
              type: project.requirements_session
              session:
                repository: acme/api
                files: [{ path: requirements.yaml, name: requirements, type: std:artifact_types/requirements }]
            produces: { submitted: [{ name: requirements, type: std:artifact_types/requirements }] }
            outcomes: { submitted: success, abandoned: failure }
            routes: { submitted: { end: completed }, abandoned: { end: rejected } }
        """;

    /// <summary>A person's triage given with their answer, applied by an action that sends it back to them.</summary>
    const string Triage = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: triage, level: ticket }
        artifact_types: [std:artifact_types/triage]
        steps:
          - id: person_triage
            decision: { type: findings.triage, prompt: std:prompts/findings_triage }
            produces: { triaged: [{ name: person_triage, type: std:artifact_types/triage }] }
            outcomes: { triaged: success, wait: failure }
            routes: { wait: { end: rejected } }
          - id: apply
            action: findings.triage
            with: { from: person_triage, complete: true }
            consumes: [{ name: person_triage }]
            routes:
              applied: { end: completed }
              invalid: person_triage
        """;

    static readonly Probe Lib = new("sessions", ("session", Template), ("triage", Triage));

    static RunCore Opened()
    {
        var core = Lib.Start("session");
        core.Advance();
        return core;
    }

    [Fact]
    public void A_submission_with_the_promised_artifacts_is_the_steps_and_ends_its_wait()
    {
        var core = Opened();
        var answer = new DecisionAnswered("define", "submitted", new Dictionary<string, string> { ["requirements"] = "sha256:r" });
        Assert.Null(core.Check(answer));
        Assert.True(core.Apply(answer).Accepted);
        Assert.Equal("sha256:r", core.State.Steps["define"].Current!.Artifacts["requirements"]);
        Assert.Empty(core.State.Waits);
    }

    [Fact]
    public void An_action_sees_who_gave_each_artifact_of_an_answer_also_after_a_hand_over()
    {
        var core = Lib.Start("triage");
        core.Advance();
        Dictionary<string, string> Given(string reference) => new() { ["person_triage"] = reference };
        HeldArtifact Held() => Assert.Single(core.ScopeFacts("apply").Artifacts);

        // A refused answer names no one.
        var first = Assert.Single(core.State.Waits).Id;
        Assert.False(core.Answer(new AnswerArgs(first, "mallory", "triaged")).Accepted);
        Assert.True(core.Answer(new AnswerArgs(first, "alice", "triaged", Artifacts: Given("sha256:1"))).Accepted);
        Assert.Contains(new StartStep("apply", 1), core.Advance());
        Assert.Equal(("sha256:1", "alice"), (Held().Reference, Held().AnsweredBy));

        core = RunCore.Resume(Lib.Libraries, Probe.Ref("triage"), JsonSerializer.Deserialize<CarriedCore>(JsonSerializer.Serialize(core.Snapshot()))!);
        Assert.Equal("alice", Held().AnsweredBy);

        // Sent back, another person answers: the new triage is theirs.
        Assert.True(core.Apply(new StepCompleted("apply", "invalid", RunCore.ZeroOutputs(core.StepById("apply")!))).Accepted);
        core.Advance();
        Assert.True(core.Answer(new AnswerArgs(Assert.Single(core.State.Waits).Id, "bob", "triaged", Artifacts: Given("sha256:2"))).Accepted);
        Assert.Contains(new StartStep("apply", 2), core.Advance());
        Assert.Equal(("sha256:2", "bob"), (Held().Reference, Held().AnsweredBy));
    }

    [Theory]
    [InlineData("other", "artifact 'other' is not declared for outcome 'submitted'")]
    [InlineData(null, "promises artifact 'requirements', which was not submitted")]
    public void A_submission_with_other_artifacts_is_refused(string? name, string error)
    {
        var core = Opened();
        var given = name is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [name] = "sha256:x" };
        var answer = new DecisionAnswered("define", "submitted", given);
        Assert.Contains(error, core.Check(answer));
        var result = core.Apply(answer);
        Assert.False(result.Accepted);
        Assert.Contains(result.Errors, e => e.Contains(error, StringComparison.Ordinal));
        Assert.Single(core.State.Waits);
    }
}
