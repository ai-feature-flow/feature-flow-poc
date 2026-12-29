namespace FeatureFlow.Interpreter.Tests.Parts;

/// <summary>What a run is given, checked before it starts (<see cref="StartChecks"/>).</summary>
public class StartChecksTests
{
    [Fact]
    public void A_missing_required_parameter_is_a_problem()
    {
        Assert.Equal(["required parameter 'tier' is not bound"], StartChecks.CheckStart(Part.Lib.Libraries, Probe.Ref("plan"), Part.Info(null)).Problems);
        Assert.Empty(StartChecks.CheckStart(Part.Lib.Libraries, Probe.Ref("plan"), Part.Info("unit")).Problems);
    }
}
