using FeatureFlow.Interpreter.Wire;

namespace FeatureFlow.Interpreter.Tests.Parts;

/// <summary>Where an answer goes (<see cref="Answers"/>).</summary>
public class AnswersTests
{
    [Fact]
    public void Routing_an_answer_changes_nothing_and_a_repeated_one_is_a_duplicate()
    {
        var part = new Part();
        var wait = part.Open(WaitKind.Intervention, "a");
        var retry = new AnswerArgs(wait.Id, "sam", Action: "retry");

        Assert.Equal(new InterventionAnswered(wait.Id, new Recovery(RecoveryKind.Retry)), Assert.IsType<Applies>(part.Answers.Route(retry)).Input);
        Assert.Single(part.Run.State.Waits);
        Assert.Equal($"{wait.Id} is an intervention: answer retry, go_to, replan, grant_attempts or end",
            Assert.IsType<Refused>(part.Answers.Route(retry with { Action = "continue" })).Error);

        part.Waits.RemoveWait(wait, WaitEnds.Answered);
        part.Run.State.Closed[0] = part.Run.State.Closed[0] with { Key = Answers.Key(retry) };

        Assert.IsType<Duplicate>(part.Answers.Route(retry));
        Assert.StartsWith("conflict", Assert.IsType<Refused>(part.Answers.Route(retry with { Action = "end", Status = "failed" })).Error);
    }
}
