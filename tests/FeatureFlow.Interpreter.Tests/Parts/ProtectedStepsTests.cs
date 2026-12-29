namespace FeatureFlow.Interpreter.Tests.Parts;

/// <summary>Protected steps a move leaves unrun (<see cref="ProtectedSteps"/>).</summary>
public class ProtectedStepsTests
{
    [Fact]
    public void A_move_past_a_protected_step_leaves_it_unrun_unless_it_was_skipped()
    {
        var part = new Part();
        part.Running("plan");
        Assert.Equal(["review"], part.Protected.Bypassed(["plan"], "read"));
        Assert.Empty(part.Protected.Bypassed(["plan"], "fan"));

        part.Run.State.Skips["review"] = "passed";

        Assert.Empty(part.Protected.Bypassed(["plan"], "read"));
    }

    [Fact]
    public void Only_a_confirmed_skip_is_noted()
    {
        var part = new Part();
        part.Running("plan");

        Assert.Empty(part.Protected.PassOver(["plan"], "read", null));
        Assert.Empty(part.Run.State.Trace);
        Assert.Equal(["review"], part.Protected.PassOver(["plan"], "read", ["review"]));
        Assert.Equal("passed_over", part.Run.State.Trace.Single().Kind);
    }
}
