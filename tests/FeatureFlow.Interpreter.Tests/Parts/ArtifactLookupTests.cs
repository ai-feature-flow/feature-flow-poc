namespace FeatureFlow.Interpreter.Tests.Parts;

/// <summary>What the run holds (<see cref="ArtifactLookup"/>).</summary>
public class ArtifactLookupTests
{
    [Fact]
    public void A_step_consumes_what_was_held_and_misses_what_was_not()
    {
        var part = new Part();
        Assert.Contains("read consumes notes, which no step has produced", part.Lookup.MissingConsumed("read"));

        part.Lookup.Hold(part.Step("plan"), part.Running("plan"), new Dictionary<string, string> { ["notes"] = "sha256:n" });

        Assert.Null(part.Lookup.MissingConsumed("read"));
        Assert.Equal("sha256:n", part.Lookup.Consumed("read").Single().Reference);
        Assert.Equal(("plan", "notes"), part.Run.State.Produced.Select(p => (p.StepId, p.Name)).Single());
    }
}
