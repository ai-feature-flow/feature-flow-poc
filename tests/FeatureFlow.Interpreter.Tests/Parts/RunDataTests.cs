namespace FeatureFlow.Interpreter.Tests.Parts;

/// <summary>The run's data and lookups (<see cref="RunData"/>).</summary>
public class RunDataTests
{
    [Fact]
    public void A_steps_branch_is_found_by_its_place_in_the_plan()
    {
        var run = new Part().Run;

        Assert.Equal(1, run.BranchOf(run.StepById("b")!, "fan"));
        Assert.True(run.InContainer("a", "fan"));
        Assert.False(run.InContainer("review", "fan"));
        Assert.Null(run.FindIn("nowhere"));
    }

    [Fact]
    public void The_run_context_keeps_only_its_newest_entries()
    {
        var run = new Part().Run;
        for (var i = 0; i <= RunContexts.MaxEntries; i++)
            run.AddContext(ContextKinds.Answer, "plan", 1, $"entry {i}");

        Assert.Equal(RunContexts.MaxEntries, run.State.Context.Count);
        Assert.Equal("entry 1", run.State.Context[0].Text);
    }
}
