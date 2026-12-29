namespace FeatureFlow.Interpreter.Tests.Parts;

/// <summary>Where the run is, and stopping it (<see cref="RunPosition"/>).</summary>
public class RunPositionTests
{
    static Part Busy()
    {
        var part = new Part();
        part.Joins.EnterContainer(part.Step("fan"));
        part.Run.State.Pending.Clear();
        part.Running("a");
        part.Open(WaitKind.Intervention, "b");
        part.Open(WaitKind.PatchApproval, "plan");
        return part;
    }

    [Fact]
    public void The_position_is_what_runs_waits_or_has_started_but_not_a_patch_approval()
    {
        var part = Busy();

        Assert.Equal(["a", "b", "fan"], part.Position.Positions());
        Assert.True(part.Position.IsBusy("fan"));
        Assert.False(part.Position.IsBusy("review"));
    }

    [Fact]
    public void A_move_stops_everything_and_leaves_only_its_target_to_enter()
    {
        var part = Busy();

        Assert.Equal(["a", "wait-1", "wait-2"], part.Position.MoveTo("review", cleanUp: false));

        Assert.Equal(["review"], part.Position.Positions());
        Assert.Contains(new CancelStep("a"), part.Run.Outbox);
        Assert.Equal(RunStatus.Running, part.Run.State.Status);
    }

    [Fact]
    public void The_end_stops_everything_and_keeps_where_the_run_was()
    {
        var part = Busy();

        part.Position.End(RunStatus.Aborted, "", "a person stopped it");

        Assert.Equal(["a", "b", "fan", "plan"], part.Run.State.StoppedAt);
        Assert.Empty(part.Run.State.InFlight);
        Assert.Empty(part.Run.State.Waits);
        Assert.Equal(new EndRun(RunStatus.Aborted), part.Run.Outbox[^1]);
    }
}
