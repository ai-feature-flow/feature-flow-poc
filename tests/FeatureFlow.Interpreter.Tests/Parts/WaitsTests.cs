namespace FeatureFlow.Interpreter.Tests.Parts;

/// <summary>Opening and closing waits, with their timers (<see cref="Waits"/>).</summary>
public class WaitsTests
{
    [Fact]
    public void Only_the_next_reminder_of_an_open_wait_counts()
    {
        var part = new Part(options: new RunOptions { ReminderInterval = TimeSpan.FromHours(1) });
        var wait = part.Open(WaitKind.Gate, "read");
        Assert.Equal([new ArmReminder(wait.Id, 1, TimeSpan.FromHours(1))], part.Run.Outbox);

        part.Waits.Remind(new ReminderDue(wait.Id, 1));
        part.Waits.Remind(new ReminderDue(wait.Id, 1));

        Assert.Equal(1, part.Run.State.Waits.Single().Reminders);
        Assert.Equal(2, part.Run.Outbox.Count);
        Assert.Equal([new ArmReminder(wait.Id, 2, TimeSpan.FromHours(1))], part.Waits.Timers());
    }

    [Fact]
    public void A_question_times_out_at_its_deadline_and_not_before()
    {
        var part = new Part();
        part.Running("plan");
        var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.True(part.Waits.OpenQuestion(new QuestionOpened("q1", "plan", "run-1/plan/1", "Which?", [], TimeSpan.FromMinutes(5), at)).Accepted);

        part.Waits.TimerFired(new WaitTimerFired("q1", at.AddMinutes(4)));
        Assert.Single(part.Run.State.Waits);
        part.Waits.TimerFired(new WaitTimerFired("q1", at.AddMinutes(5)));

        Assert.Empty(part.Run.State.Waits);
        Assert.Equal(WaitEnds.TimedOut, part.Run.State.Closed.Single().How);
    }
}
