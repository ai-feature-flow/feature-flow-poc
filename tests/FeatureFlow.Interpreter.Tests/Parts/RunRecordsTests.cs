namespace FeatureFlow.Interpreter.Tests.Parts;

/// <summary>What the shell records, drained once (<see cref="RunRecords"/>).</summary>
public class RunRecordsTests
{
    [Fact]
    public void Counters_are_taken_only_when_they_changed()
    {
        var part = new Part();
        part.Running("plan");

        Assert.Equal("plan", Assert.Single(part.Records.TakeStepCounters()).StepId);
        Assert.Empty(part.Records.TakeStepCounters());
        part.Run.Record("plan").AttemptsUsed++;
        Assert.Single(part.Records.TakeStepCounters());
    }

    [Fact]
    public void A_wait_opened_and_closed_between_two_records_is_never_shown()
    {
        var part = new Part();
        part.Waits.RemoveWait(part.Open(WaitKind.Intervention, "a"), WaitEnds.Withdrawn);
        var open = part.Open(WaitKind.Intervention, "b");

        var shown = Assert.Single(part.Records.TakeWaitChanges().Waits);

        Assert.Equal(open.Id, shown.WaitId);
        Assert.Equal("ticket.escalation", part.Records.Describe(open).Type);
        Assert.Empty(part.Records.TakeWaitChanges().Waits);
    }
}
