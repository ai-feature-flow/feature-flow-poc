using FeatureFlow.Model;
using FeatureFlow.Model.Plans;

namespace FeatureFlow.Interpreter.Tests.Parts;

/// <summary>Checking and applying a patch (<see cref="PlanPatches"/>).</summary>
public class PlanPatchesTests
{
    static PatchDocument SetAttempts(Part part, Proposer by, int baseRevision = 1) =>
        new("run-1", by, "more tries", baseRevision, by.Type == "agent" ? "fan" : null,
            [new PatchOp("set", "read", Part.At, Field: "limits", Value: Model.Yaml.YamlWriter.Read("{\"attempts\": 5}", "test"))], Part.At);

    [Fact]
    public void Checking_a_patch_changes_nothing_and_applying_it_makes_a_revision()
    {
        var part = new Part();
        var patch = SetAttempts(part, new Proposer("human", null));

        var (d, next, pending) = part.Patches.CheckPatch(patch, null);
        Assert.False(d.HasErrors, string.Join("\n", d));
        Assert.Empty(pending);
        Assert.Equal(5, next!.FindStep("read", next.Root)!.Limits!.Attempts);
        Assert.Equal(1, part.Run.State.Revision);

        Assert.Equal(PatchStatus.Applied, part.Patches.Propose(patch, null).Status);
        Assert.Equal(2, part.Run.State.Revision);
        Assert.Equal(5, part.Run.Allowance(part.Step("read")));
        Assert.Equal(PatchStatus.Rejected, part.Patches.Propose(patch, null).Status);
    }

    [Fact]
    public void An_agents_patch_waits_for_a_person_unless_its_level_is_autonomous()
    {
        var asked = new Part();
        Assert.Equal(PatchStatus.Pending, asked.Patches.Propose(SetAttempts(asked, new Proposer("agent", "plan")), asked.Step("plan")).Status);
        Assert.Equal(WaitKind.PatchApproval, asked.Run.State.Waits.Single().Kind);
        Assert.Equal(1, asked.Run.State.Revision);

        var alone = new Part(options: new RunOptions { AutonomousLevels = ["ticket"] });
        Assert.Null(alone.Patches.WhyApprove());
        Assert.Equal(PatchStatus.Applied, alone.Patches.Propose(SetAttempts(alone, new Proposer("agent", "plan")), alone.Step("plan")).Status);
    }
}
