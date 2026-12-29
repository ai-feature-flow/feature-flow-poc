namespace FeatureFlow.Interpreter.Tests.Parts;

/// <summary>What a step's activity is given (<see cref="StepSpecs"/>).</summary>
public class StepSpecsTests
{
    [Fact]
    public void A_steps_inputs_are_evaluated_and_its_activity_named()
    {
        var (spec, error) = new Part().Specs.StepSpec("a");

        Assert.Null(error);
        Assert.Equal((StepActivity.Engine, "test.run"), (spec!.Activity, spec.What));
        Assert.Equal(["unit"], Assert.IsType<IEnumerable<object?>>(spec.Inputs["tier_tags"], exactMatch: false));
    }

    [Fact]
    public void A_step_that_misses_what_it_consumes_cannot_start()
    {
        var specs = new Part().Specs;

        Assert.StartsWith("check 32", specs.StepSpec("read").Error);
        Assert.Null(specs.StepSpec("read", atStart: false).Error);
        Assert.Equal("ff/ticket/run-1", specs.WorkBranch());
    }
}
