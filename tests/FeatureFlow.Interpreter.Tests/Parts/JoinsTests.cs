using FeatureFlow.Model;

namespace FeatureFlow.Interpreter.Tests.Parts;

/// <summary>A join returns its outcome and routes nothing itself (<see cref="Joins"/>).</summary>
public class JoinsTests
{
    static Part Entered()
    {
        var part = new Part();
        Assert.Null(part.Joins.EnterContainer(part.Step("fan")));
        Assert.Equal(["a", "b"], part.Run.State.Pending.Select(e => e.StepId));
        return part;
    }

    [Theory]
    [InlineData(OutcomeClass.Success, "completed")]
    [InlineData(OutcomeClass.Failure, "any_failed")]
    public void The_last_branchs_end_decides_the_join(OutcomeClass last, string outcome)
    {
        var part = Entered();
        var fan = part.Step("fan");

        Assert.Null(part.Joins.BranchEnded(fan, 0, OutcomeClass.Success));
        Assert.Equal(outcome, part.Joins.BranchEnded(fan, 1, last));

        Assert.False(part.Run.State.Containers["fan"].Active);
        Assert.Null(part.Run.State.Steps["fan"].Current!.Outcome);
        Assert.Null(part.Joins.BranchEnded(fan, 1, last));
    }

    [Fact]
    public void A_branch_entered_again_opens_the_decided_join_and_keeps_the_others()
    {
        var part = Entered();
        var fan = part.Step("fan");
        part.Joins.BranchEnded(fan, 0, OutcomeClass.Success);
        part.Joins.BranchEnded(fan, 1, OutcomeClass.Failure);

        part.Joins.Reopen(part.Step("b"));

        Assert.Equal([BranchStatus.Succeeded, BranchStatus.Running], part.Run.State.Containers["fan"].Branches);
        Assert.Equal("completed", part.Joins.BranchEnded(fan, 1, OutcomeClass.Success));
    }
}
