using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Providers.Abstractions;
using Temporalio.Exceptions;
using static FeatureFlow.Engine.Agent.AgentStep;

namespace FeatureFlow.Engine.Agent;

/// <summary>A report the engine took.</summary>
/// <param name="Report">The report, its artifacts as references in the artifact store.</param>
/// <param name="Paths">Its artifacts as the agent named them, paths in its output folder.</param>
internal sealed record CollectedReport(StepReport Report, IReadOnlyDictionary<string, string> Paths);

/// <summary>Takes the report of a session that ended, and checks its artifacts, within the step's correction turns.</summary>
internal sealed class StepCollection(AgentStep step, SandboxHandle sandbox)
{
    readonly StepCall call = step.Call;
    readonly AgentStepSettings settings = step.Settings;
    readonly CancellationToken ct = step.Token;
    readonly Dictionary<string, ArtifactTypeItem?> artifactTypes = new(StringComparer.Ordinal);

    /// <summary>How often the agent stopped after a rejected report and was told to correct it.</summary>
    int continuations;

    /// <summary>
    /// The report the engine tools recorded, else the session's own. Without one to take, the message that asks the agent
    /// to correct it, while correction turns remain; past them the attempt fails.
    /// </summary>
    public async Task<(CollectedReport? Collected, string Correction)> CollectAsync(AgentResult result)
    {
        var reports = await step.ReportsAsync();
        var rejected = reports.Count(r => !r.Accepted);
        StepReport? candidate = null;
        // The last report counts (docs/04 section 3.3), so a report the engine rejected after accepting it is not taken.
        if (reports.LastOrDefault() is { Accepted: true, Report: { } accepted })
            candidate = accepted;
        else if (result.Report is { } own)
            candidate = own;

        if (candidate is not null)
        {
            var (stored, problems) = await CheckArtifactsAsync(candidate);
            if (problems.Count == 0)
                return (new CollectedReport(candidate with { Artifacts = stored }, candidate.Artifacts), "");
            // An artifact that breaks its type is rejected like a report, from the same allowance of correction turns.
            var all = await step.ReportsAsync();
            await step.RecordAsync(new RecordBatch(Reports: [new ReportRecord(step.Key, all.Count + 1, false, null, problems, DateTimeOffset.UtcNow)]));
            rejected = all.Count(r => !r.Accepted) + 1;
            if (rejected > settings.Limits.CorrectionTurns)
                throw new StepWorkException($"the report was rejected {rejected} times; the attempt has failed: its artifacts still break their types: " +
                                            string.Join("; ", problems.Take(5)));
            return (null, "The engine checked the artifacts you reported against their types and found errors:\n" +
                          string.Join("\n", problems.Select(e => "- " + e)) + "\n" +
                          $"Fix the files in your output folder and call report again " +
                          $"(correction turn {rejected} of {settings.Limits.CorrectionTurns}).");
        }

        if (rejected > settings.Limits.CorrectionTurns)
            throw new StepWorkException($"the report was rejected {rejected} times; the attempt has failed: " +
                                        string.Join("; ", reports.LastOrDefault(r => !r.Accepted)?.Errors ?? []));
        if (rejected > 0 && reports.Last() is { Accepted: false } last && continuations++ < settings.Limits.CorrectionTurns)
        {
            // The agent stopped after a rejection without correcting: give it the errors in the same session.
            return (null, $"The engine rejected your report:\n{string.Join("\n", last.Errors.Select(e => "- " + e))}\nFix what it names and call report again.");
        }

        throw new StepWorkException("the agent ended without reporting" + (result.Detail is { Length: > 0 } d ? $" ({result.End}: {Trim(d)})" : ""));
    }

    /// <summary>
    /// Verify (docs/04 section 3.1, step 5; docs/01 section 5.4; LOG 246): copies each artifact of an accepted report out of
    /// the sandbox, once, and checks the stored bytes against the declared type: it reads in its format, fits its schema
    /// or Markdown structure, and passes the type's own validators through the validator providers. The engine reads what
    /// it stored, never what the agent says about it, so an agent cannot pass by declaring its artifact valid. The
    /// references are what the step keeps; nothing after this reads the output folder again.
    /// </summary>
    async Task<(IReadOnlyDictionary<string, string> Stored, IReadOnlyList<string> Errors)> CheckArtifactsAsync(StepReport report)
    {
        var stored = new Dictionary<string, string>(StringComparer.Ordinal);
        var errors = new List<string>();
        var success = call.Contract.Outcomes.Any(o => o.Name == report.Outcome && o.Class == "success");
        IReadOnlyList<FindingRecord>? findings = null;   // the run's ledger, for a type rule that names its findings (LOG 511)
        foreach (var (name, path) in report.Artifacts.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var reference = Must(await step.Sandboxes.CopyOutAsync(sandbox, $"{step.Paths.Output}/{path}", ct), $"copy out artifact {name}").Id;
            stored[name] = reference;
            var declared = call.Contract.Artifacts.FirstOrDefault(a => a.Name == name && (a.Outcome == report.Outcome || (a.Outcome is null && success)))?.Type;
            if (declared is null)
                continue;
            var type = await ArtifactTypeAsync(declared)
                       ?? throw new StepCannotAnswerException($"artifact {name}'s type {declared} is not in the run's libraries, so it cannot be checked");
            try
            {
                if (type.Validators.Count > 0)
                    findings ??= Must(await step.Records.QueryAsync<FindingRecord>(Queries.Findings, new Dictionary<string, string> { ["run_id"] = call.Step.RunId }, ct));
                errors.AddRange(await ArtifactTypeCheck.CheckAsync(type, name, declared, path, await step.TextAsync(reference), reference, step.Providers, findings ?? [], ct));
            }
            catch (ArtifactCheckException e) when (e.Infrastructure)
            {
                throw new ApplicationFailureException(e.Message, errorType: "infrastructure");
            }
            catch (ArtifactCheckException e)
            {
                throw new StepCannotAnswerException(e.Message);
            }
        }

        if (errors.Count > 0)
            await step.EventAsync("artifacts_invalid", string.Join("\n", errors));
        return (stored, errors);
    }

    /// <summary>The artifact type a reference names, read from the run's library lock (docs/08 section 5): the run's version of it.</summary>
    async Task<ArtifactTypeItem?> ArtifactTypeAsync(string declared)
    {
        if (artifactTypes.TryGetValue(declared, out var cached))
            return cached;
        var lockDocument = await step.LockAsync();
        return artifactTypes[declared] = await lockDocument.ArtifactTypeAsync(declared, step.TextAsync);
    }
}
