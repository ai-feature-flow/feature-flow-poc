using System.Globalization;
using System.Text.Json;
using FeatureFlow.Api.Contracts;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Providers.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using static FeatureFlow.Api.ApiHttp;

namespace FeatureFlow.Api;

public static partial class ApiApp
{
    sealed partial class Handlers
    {
        /// <summary>A step's detail (A3): its executions, waits, findings, events, staged patch and pending instructions, in one read.</summary>
        public void MapSteps(WebApplication app)
        {
            app.MapGet("/runs/{id}/steps/{step}", (HttpContext c, string id, string step) => access.Guard(c, caller => StepDetailAsync(c, caller, id, step)))
                .Described<StepDetail>("getStepDetail", 200, 404);
        }

        /// <summary>
        /// One step of a run (A3), for a viewer of the run. Its executions, oldest first, from the timeline (each <c>started</c>
        /// entry, numbered as it says) and the artifact index, each with its artifacts, agent sessions, report calls
        /// and questions (by step key <c>&lt;run&gt;/&lt;step&gt;/&lt;n&gt;</c>); its waits, open first; its findings and finding
        /// steps (<see cref="FindingStepsOf"/>); its events merged oldest first from the timeline, its agent events, the overrides
        /// on it, the answers to its waits and the finding events of its finding steps; the patch its agent has staged while the
        /// latest execution runs; and the <c>instruct</c> overrides the run applied that its next prompt still reads
        /// (<see cref="StepExecutions.ExecutionsOver"/>). A step the run
        /// has neither recorded nor planned is 404.
        /// </summary>
        public async Task<IResult> StepDetailAsync(HttpContext context, Caller caller, string id, string step)
        {
            var ct = context.RequestAborted;
            if (await access.VisibleRunAsync(caller, id, ct) is not { } run)
                return Error(404, $"no run {id}");
            var p = new Dictionary<string, string> { ["run_id"] = id };
            var timeline = (await services.Records.QueryAsync<TimelineRecord>(Queries.Timeline, new Dictionary<string, string>(p) { ["after"] = "0" }, ct)).Unwrap();
            var plan = (await plans.LoadPlanAsync(run, null, null, ct)).Plan?.Plan;
            var planned = plan?.StepById(step);
            if (planned is null && timeline.All(t => t.StepId != step))
                return Error(404, $"no step {step} in run {id}");

            var artifacts = (await services.Records.QueryAsync<ArtifactRecord>(Queries.Artifacts, p, ct)).Unwrap().Where(a => a.RunId == id && a.StepId == step).ToList();
            var runs = StepExecutions.RunsOf(timeline, step);
            var numbers = runs.Select(r => r.Number).Concat(artifacts.Select(a => a.Execution)).Distinct().Order().ToList();
            var agentEvents = new Dictionary<int, IReadOnlyList<AgentEventRecord>>();
            var executions = new List<StepExecutionView>();
            foreach (var n in numbers)
            {
                var key = new Dictionary<string, string> { ["step_key"] = $"{id}/{step}/{n.ToString(CultureInfo.InvariantCulture)}" };
                agentEvents[n] = (await services.Records.QueryAsync<AgentEventRecord>(Queries.AgentEvents, key, ct)).Unwrap();
                var reports = (await services.Records.QueryAsync<ReportRecord>(Queries.Reports, key, ct)).Unwrap();
                var questions = (await services.Records.QueryAsync<QuestionRecord>(Queries.Questions, key, ct)).Unwrap();
                var ofExecution = artifacts.Where(a => a.Execution == n).ToList();
                var sessions = ofExecution.Select(a => SessionOf(a, ArtifactNames.PromptType) ?? SessionOf(a, ArtifactNames.TranscriptType)).OfType<int>().Distinct().Order()
                    .Select(s => new AgentSessionView(s, ofExecution.LastOrDefault(a => SessionOf(a, ArtifactNames.PromptType) == s)?.Ref,
                        ofExecution.LastOrDefault(a => SessionOf(a, ArtifactNames.TranscriptType) == s)?.Ref))
                    .ToList();
                var r = runs.LastOrDefault(x => x.Number == n);
                executions.Add(new StepExecutionView(n, r?.StartedAt, r?.EndedAt, r?.Outcome, r?.Then, ofExecution.Select(RecordViews.ArtifactViewOf).ToList(), sessions,
                    reports.Select(x => new StepReportView(x.Sequence, x.Accepted, x.Report?.Outcome, x.Report?.Summary, x.Errors, x.At)).ToList(),
                    questions.Select(q => new StepQuestionView(q.QuestionId, q.Text, q.Options, q.Status, q.Answer, q.At)).ToList()));
            }

            var waitRecords = (await services.Records.QueryAsync<WaitRecord>(Queries.Waits, p, ct)).Unwrap().Where(w => w.Kind != "" && w.StepId == step)
                .OrderByDescending(w => w.Open).ThenByDescending(w => w.Open ? DateTimeOffset.MinValue : w.UpdatedAt).ToList();
            var answers = (await services.Records.QueryAsync<AnswerRecord>(Queries.Answers, p, ct)).Unwrap();
            var waits = await waitReading.WaitViewsAsync(caller, run, waitRecords, answers, ct);
            var overrides = (await services.Records.QueryAsync<OverrideRecord>(Queries.Overrides, p, ct)).Unwrap()
                .GroupBy(o => o.OverrideId).Select(g => g.Last()).Where(o => o.StepId == step).ToList();

            var findingSteps = FindingStepsOf(plan, step);
            var ledger = await FindingReads.LedgerAsync(services, id, ct);
            var reads = new FindingReads(services, access, plans, ledger, ct);
            reads.Know(id, plan, answers);
            var findings = new List<FindingView>();
            var findingEvents = new List<StepEventView>();
            foreach (var f in ledger.Findings.Where(f => f.RunId == id))
            {
                var ours = reads.HistoryOf(f).Where(e => e.StepId is { } s && findingSteps.Contains(s)).ToList();
                if (ours.Count == 0 && !findingSteps.Contains(f.Source))
                    continue;
                findings.Add(await reads.ViewAsync(f));
                findingEvents.AddRange(ours.Select(e => new StepEventView(e.At, StepEventSource.Finding, e.Kind, null,
                    e.Reason is { } why ? $"{f.Finding.Title}: {e.State}: {why}" : $"{f.Finding.Title}: {e.State}", e.Actor, f.FindingId)));
            }

            var waitIds = waitRecords.Select(w => w.WaitId).ToHashSet(StringComparer.Ordinal);
            var events = new List<StepEventView>();
            int? execution = null;
            foreach (var t in timeline.Where(t => t.StepId == step))
            {
                if (t.Kind is "started" or "resumed")
                    execution = t.Execution ?? execution;
                events.Add(new StepEventView(t.At, StepEventSource.Timeline, t.Kind, execution, t.Detail ?? "", null));
            }

            events.AddRange(agentEvents.SelectMany(x => x.Value.Select(e => new StepEventView(e.At, StepEventSource.Agent, e.Kind, x.Key, e.Detail, null))));
            events.AddRange(overrides.Select(o => new StepEventView(o.At, StepEventSource.Override, o.Key, null, OverrideTextOf(o), o.Actor)));
            events.AddRange(answers.Where(a => waitIds.Contains(a.WaitId) && a.State is not (DeliveryStates.Sent or DeliveryStates.Pending)).Select(a =>
                new StepEventView(a.At, StepEventSource.Answer, RecordViews.ArgsOf(a.Answer) is { } args ? RecordViews.ChoiceOf(args) : "", null,
                    a.Reason is { } why ? $"{why} ({a.Result})" : a.Result, a.Actor)));
            events.AddRange(findingEvents);

            var latest = executions.LastOrDefault();
            var staged = latest is { StartedAt: not null, EndedAt: null } ? StepExecutions.StagedOf(latest.Number, agentEvents[latest.Number]) : null;
            var (lastSuccess, executionAt) = StepExecutions.ExecutionsOver(timeline, step, planned);
            var instructions = overrides
                .Where(o => o.Key is Overrides.Instruct or Overrides.InstructProtected && o.State == DeliveryStates.Delivered
                            && executionAt(o.At) >= lastSuccess && o.Change.TryGetValue("text", out _))
                .Select(o => new InstructionView(o.OverrideId, o.Actor, o.Change["text"], o.At)).ToList();

            return Results.Json(new StepDetail(id, step, executions, waits, findings, [.. findingSteps.Order(StringComparer.Ordinal)],
                [.. events.OrderBy(e => e.At)], staged, instructions), Json);
        }

        /// <summary>
        /// The step and its finding steps (plan s1.7): the action steps in its innermost group that consume an artifact it
        /// produces, since the engine's actions, not agents, write the ledger (<c>assess</c> → <c>record</c>, <c>triage</c> →
        /// <c>apply_triage</c>). Only the step itself when the plan cannot be read or does not hold it.
        /// </summary>
        static HashSet<string> FindingStepsOf(Plan? plan, string step)
        {
            var steps = new HashSet<string>(StringComparer.Ordinal) { step };
            if (plan?.StepById(step) is not { } s)
                return steps;
            var produced = s.Produces.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
            var group = PlanReading.GroupIdOf(s.Scope);
            foreach (var other in plan.AllSteps.Where(o => o.Form == Model.Plans.StepForm.Action && o.Id != step && PlanReading.GroupIdOf(o.Scope) == group
                                                       && o.Consumes.Any(c => produced.Contains(c.Name))))
                steps.Add(other.Id);
            return steps;
        }
    }

    /// <summary>An override as an event's text: its change, its reason and the run's reply.</summary>
    static string OverrideTextOf(OverrideRecord o) =>
        string.Join("; ", o.Change.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}: {c.Value}")
            .Concat(o.Reason is { } why ? [$"reason: {why}"] : []).Append(o.Result));
}
