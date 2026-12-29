namespace FeatureFlow.Interpreter.Tests.Parts;

/// <summary>What a step must report (<see cref="StepContracts"/>).</summary>
public class StepContractsTests
{
    [Fact]
    public void A_report_is_held_to_the_steps_outcomes_and_promised_artifacts()
    {
        var plan = new Part().Step("plan");
        List<string> Errors(StepCompleted c)
        {
            var errors = new List<string>();
            StepContracts.CheckOutputs(plan, c, errors);
            return errors;
        }

        Assert.Empty(Errors(new StepCompleted("plan", "planned", StepContracts.ZeroOutputs(plan), new Dictionary<string, string> { ["notes"] = "sha256:n" })));
        Assert.Equal(["plan: outcome 'planned' promises artifact 'notes', which was not produced"], Errors(new StepCompleted("plan", "planned", StepContracts.ZeroOutputs(plan))));
        Assert.Contains("'shipped' is not an outcome of the step", Assert.Single(Errors(new StepCompleted("plan", "shipped"))));
    }
}
