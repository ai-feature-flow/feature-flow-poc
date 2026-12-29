namespace FeatureFlow.Providers.Abstractions;

/// <summary>
/// The names the engine indexes beside declared artifacts (LOG 393, 404): an agent session's transcript and prompt,
/// <c>transcript:&lt;n&gt;</c> and <c>prompt:&lt;n&gt;</c> (the <c>kind:</c> form of evidence's <c>evidence:&lt;type&gt;</c>, which no
/// declared artifact can take), and each accepted plan revision, under no step with its revision as the execution. Under no
/// step too, for a restart (docs/05 section 5): what a root run was started with (<see cref="RunStart"/>) and its state when
/// it ended (<see cref="RunState"/>).
/// </summary>
public static class ArtifactNames
{
    public const string TranscriptType = "transcript";
    public const string PromptType = "prompt";
    public const string PlanRevision = "plan_revision";
    public const string RunStart = "run_start";
    public const string RunState = "run_state";

    public static string Transcript(int session) => $"{TranscriptType}:{session}";

    public static string Prompt(int session) => $"{PromptType}:{session}";

    /// <summary>Whether an indexed record is the engine's own, kept for a restart and not shown.</summary>
    public static bool ForRestartOnly(ArtifactRecord record) => record is { StepId: "", Name: RunStart or RunState };

    /// <summary>Whether an indexed record is a transcript, a prompt, a plan revision or kept for a restart: never consumed by a parent.</summary>
    public static bool ForPeopleOnly(ArtifactRecord record) =>
        record.StepId.Length == 0
        || record.Name.StartsWith(TranscriptType + ":", StringComparison.Ordinal)
        || record.Name.StartsWith(PromptType + ":", StringComparison.Ordinal);
}
