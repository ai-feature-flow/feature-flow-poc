namespace FeatureFlow.Interpreter.Tests.Parts;

/// <summary>Interactive sessions (<see cref="Sessions"/>).</summary>
public class SessionsTests
{
    [Fact]
    public void A_gate_is_a_session_only_once_the_shell_opened_one()
    {
        var part = new Part("session");
        var wait = part.Open(WaitKind.Gate, "define");
        Assert.Null(part.Sessions.SessionStep(wait.Id));

        Assert.True(part.Waits.OpenSession(new GateSessionOpened(wait.Id)).Accepted);

        Assert.Equal("define", part.Sessions.SessionStep(wait.Id)!.Id);
        var facts = part.Sessions.SessionFacts("define");
        Assert.Equal(("acme/api", "submitted", "abandoned"), (facts.Repository, facts.SubmitOutcome, facts.AbandonOutcome));
        Assert.Equal("requirements.yaml", Assert.Single(facts.Files).Path);
    }
}
