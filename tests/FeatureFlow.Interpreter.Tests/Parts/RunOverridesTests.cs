using FeatureFlow.Interpreter.Wire;

namespace FeatureFlow.Interpreter.Tests.Parts;

/// <summary>A person's overrides (<see cref="RunOverrides"/>).</summary>
public class RunOverridesTests
{
    [Fact]
    public void Skipping_a_running_step_cancels_it_once_confirmed()
    {
        var part = new Part();
        part.Running("a");
        var skip = new StepSkipped("a", "passed", "sam", "done by hand", false);
        Assert.Equal(["a"], part.Overrides.SteeringCheck(skip)!.Confirm!.Cancels);

        Assert.True(part.Overrides.Steer(skip with { Confirmed = new Impact([], ["a"]) }).Accepted);

        Assert.Equal([new CancelStep("a")], part.Run.Outbox);
        Assert.Equal(["a"], part.Run.State.Pending.Select(e => e.StepId));
        Assert.Equal("passed", part.Run.State.Skips["a"]);
    }

    [Fact]
    public void A_protected_step_needs_the_variant_and_a_grant_its_ceiling()
    {
        var part = new Part(options: new RunOptions { HardStepCeiling = 4 });

        Assert.Contains("is protected", part.Overrides.SteeringCheck(new StepSkipped("review", "valid", "sam", "why", false))!.Error);
        Assert.Null(part.Overrides.GrantError("plan", 1, false, null));
        Assert.Contains("above the hard ceiling of 4", part.Overrides.GrantError("plan", 2, false, null));
    }
}
