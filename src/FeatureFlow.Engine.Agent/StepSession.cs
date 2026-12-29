using System.Text;
using System.Text.Json;
using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Providers.Abstractions;
using Microsoft.Extensions.Logging;
using Temporalio.Activities;
using Temporalio.Exceptions;
using static FeatureFlow.Engine.Agent.AgentActivities;

namespace FeatureFlow.Engine.Agent;

sealed partial class Run
{
    /// <summary>
    /// The step's deadline, <c>limits.timeout</c> from its first attempt (default 4 hours), kept in the record store so
    /// a retry after the activity's own timeout does not start the clock again. Time spent on open questions is
    /// added to it (<see cref="PastDeadlineAsync"/>).
    /// </summary>
    async Task<DateTimeOffset> DeadlineAsync()
    {
        var limit = call.Timeout ?? AgentLimits.DefaultTimeout;
        if ((await EventsAsync()).FirstOrDefault(e => e.Kind == "deadline") is { } recorded)
            return recorded.At + limit;
        var now = DateTimeOffset.UtcNow;
        await RecordAsync(new RecordBatch(AgentEvents: [new AgentEventRecord(key, "deadline", (now + limit).ToString("O"), now)]));
        return now + limit;
    }

    /// <summary>
    /// Whether the step is out of time: past its deadline extended by the time any of its questions was open, so a
    /// slow human never fails a step (LOG 106). The questions are read only once the deadline itself has passed.
    /// </summary>
    async Task<bool> PastDeadlineAsync()
    {
        var now = DateTimeOffset.UtcNow;
        return now >= deadline && now >= deadline + await QuestionWaitAsync(now);
    }

    /// <summary>How long one or more of the step's questions has been open, counting overlapping questions once.</summary>
    async Task<TimeSpan> QuestionWaitAsync(DateTimeOffset now)
    {
        var opened = (await EventsAsync()).Where(e => e is { Kind: AgentEndpoint.QuestionOpenedEvent, Data.QuestionId: not null })
            .GroupBy(e => e.Data!.QuestionId!).ToDictionary(g => g.Key, g => g.Min(e => e.At));
        var questions = Must(await owner.Records.QueryAsync<QuestionRecord>(Queries.Questions, new Dictionary<string, string> { ["step_key"] = key }, ct));
        var spans = questions.Where(q => opened.ContainsKey(q.QuestionId))
            .Select(q => (From: opened[q.QuestionId], To: q.Status == QuestionRecord.Open ? now : q.At))
            .OrderBy(x => x.From);
        var total = TimeSpan.Zero;
        var reached = DateTimeOffset.MinValue;
        foreach (var (from, to) in spans)
        {
            var start = from > reached ? from : reached;
            if (to > start)
                total += to - start;
            if (to > reached)
                reached = to;
        }

        return total;
    }

    /// <summary>docs/04 section 1: an agent that ran out of time is a work result. Its commits are kept on the hidden reference.</summary>
    async Task OutOfTimeAsync(AgentSession? session)
    {
        if (session is not null)
            await runtime.StopAsync(session, CancellationToken.None);
        throw new StepWorkException($"the step ran out of time: its limit of {(call.Timeout ?? AgentLimits.DefaultTimeout).TotalMinutes:F0} minutes from {deadline - (call.Timeout ?? AgentLimits.DefaultTimeout):O}, not counting time its questions were open, has passed");
    }

    /// <summary>The first prompt: the library's reporting preamble, where the step's files are, why it runs again, the run context, and the rendered task.</summary>
    async Task<string> PromptAsync(bool interrupted)
    {
        var preamble = await PreambleAsync();
        var text = new StringBuilder();
        if (preamble is not null)
            text.Append(preamble.TrimEnd()).Append("\n\n");
        text.Append("## This step\n\n")
            .Append($"- Your working directory is the checkout of `{repo.FullName}` on branch `{workBranch}`: `{paths.Checkout}`.")
            .Append(settings.WriteAccess == "none" ? " It is read-only.\n" : "\n")
            .Append($"- Your output folder is `{paths.Output}`.\n")
            .Append($"- The inputs manifest is `{paths.InputsManifest}`.\n");
        if (interrupted)
            text.Append("- An earlier attempt of this step was interrupted. Its commits are already in the checkout: continue from them.\n");
        if (settings.Causes is { } causes)
            text.Append('\n').Append(causes.TrimEnd()).Append('\n');
        if (settings.RunContext is { } context)
            text.Append('\n').Append(context.TrimEnd()).Append('\n');
        if (settings.Planning is { } planning)
            text.Append('\n').Append(PlanningAuthority(planning)).Append('\n');
        text.Append('\n').Append(settings.TaskText ?? $"Do the work of the {call.What} role.");
        return text.ToString();
    }

    /// <summary>The run-context paragraph of a step with <c>planning</c> (design note s5), its parts as its grant has them.</summary>
    static string PlanningAuthority(Model.Plans.PlanningGrant planning)
    {
        var self = planning.Targets.Contains(AgentEndpoint.Self);
        var parent = planning.Targets.Contains(AgentEndpoint.Parent);
        var plans = (self, parent) switch
        {
            (true, true) => "this run's plan and to the plan of the run that started it",
            (false, true) => "the plan of the run that started this one",
            _ => "this run's plan",
        };
        var text = new StringBuilder("## Planning authority\n\n")
            .Append($"You may propose a small change to {plans} with the engine tools `inspect_plan` and `propose_patch`, when the work needs ")
            .Append("something the plan did not foresee: a step to add, a route to change. For a larger change, to the requirements or the delivery plan, ")
            .Append("report `blocked` and say why: the planner revises the plan. You never change a step's role. A change to a protected step, or one ")
            .Append("that would leave it unrun, needs a person.");
        if (self && planning.Approval)
            text.Append(" A person approves every change to this run's plan before it applies.");
        text.Append("\n\nA proposal takes effect only when you report. Finish your work and call `report` with your outcome as usual.");
        if (self)
            text.Append(" If the change is applied, the run continues at its `resume_at` instead of your outcome's route; if a person rejects it, ")
                .Append("your outcome's route is followed.");
        if (parent)
            text.Append(" A change to the parent's plan goes to the parent run, which decides it; this run continues by your outcome.");
        return text.ToString();
    }

    async Task<string?> PreambleAsync()
    {
        if (settings.TaskLibrary is null)
            return null;
        var lockDocument = JsonSerializer.Deserialize<LibraryLock>(await TextAsync(spec.LockRef), Json)!;
        var library = lockDocument.Libraries.FirstOrDefault(l => l.Name == settings.TaskLibrary);
        return library?.Files.TryGetValue("prompts/reporting_preamble.md", out var hash) == true ? await TextAsync(hash) : null;
    }

    /// <summary>
    /// Starts or re-attaches to the session, supervises it, and collects a report, continuing the session with
    /// the errors of a rejected report while correction turns remain. The record store's session events say
    /// which session is current, so a new worker picks up where the last left off.
    /// </summary>
    async Task<StepReport> SuperviseAndCollectAsync(bool interrupted)
    {
        var (session, number, message) = await LatestSessionAsync();
        AgentSession? running = null;
        if (await PastDeadlineAsync())
            await OutOfTimeAsync(null);
        if (session is not null && message is null && reattached)
        {
            var attached = await runtime.AttachAsync(sandbox, task with { Session = number }, ct);
            if (attached.Ok)
                running = attached.Value;
            else
                message = Interrupted;
        }
        else if (session is not null && !reattached)
            // A new sandbox holds no session to resume: a fresh session, told the attempt was interrupted (docs/04 section 3.2).
            message = Interrupted;

        if (message == Interrupted)
            await CheckResumesAsync();
        var continuations = 0;
        var fresh = !reattached;
        while (true)
        {
            if (running is null)
            {
                if (number == 0 || fresh)
                {
                    number++;
                    // docs/03 section 6.3 (P7): the rendered task is stored as an artifact and its hash recorded with the attempt.
                    var prompt = await PromptAsync(interrupted || number > 1);
                    var stored = Must(await owner.Store.PutAsync(new MemoryStream(Encoding.UTF8.GetBytes(prompt)), ct), "store the prompt");
                    events.Add($"prompt of session {number}: {stored.Id}");
                    await EventAsync("prompt", stored.Id);
                    // Indexed as it is stored, so a person reads it like any artifact (LOG 393).
                    await RecordAsync(new RecordBatch(Artifacts: [new ArtifactRecord(call.Step.RunId, call.Step.StepId, call.Step.Execution, ArtifactNames.Prompt(number), ArtifactNames.PromptType,
                        stored.Id, null, false, DateTimeOffset.UtcNow)]));
                    running = Must(await runtime.StartAsync(sandbox, task with { Session = number, TaskText = prompt }, limits, ct), "start the agent");
                    fresh = false;
                }
                else
                {
                    number++;
                    running = Must(await runtime.ContinueAsync(sandbox, task with { Session = number }, limits, message!, ct), "continue the session");
                }

                await EventAsync("session", $"{number} started", new() { Session = number });
                // docs/08 section 6.1: the record names the runtime instance and model each step ran on (LOG 267).
                events.Add($"session {number} started on runtime {spec.Mapping?.AgentRuntime ?? owner.Providers.Instances("agent_runtime").FirstOrDefault().Name}"
                           + $" with model {spec.Mapping?.Model ?? "of the runtime"}");
            }

            await SuperviseAsync(running, number);
            var result = Must(await runtime.GetResultAsync(running, ct), "read the session's result");
            if (result.End == SessionEnd.EngineUnreachable && await LastContactAsync() is { } contact
                && DateTimeOffset.UtcNow - contact < (result.QuietWindow ?? TimeSpan.FromSeconds(60)))
                // The marker is the agent's to write: the engine believes an outage only when its own records show
                // no call from the step for as long as the client holds before it gives up (LOG 98).
                result = result with
                {
                    End = SessionEnd.Failed,
                    Detail = $"the session claimed the engine was unreachable, but the engine took a call from it at {contact:O}",
                };
            if (result.End == SessionEnd.Failed && await RefusedModelRequestsAsync() is { } refused)
                // A runtime may print a refusal as text it does not parse (LOG 499): the engine's own model records decide.
                result = result with { End = SessionEnd.ModelRefused, Detail = refused + (result.Detail is { Length: > 0 } said ? $"; the runtime said: {Trim(said)}" : "") };
            await EventAsync("session", $"{number} ended {result.End}", new() { Session = number, End = result.End });
            if (result.Transcript is { } transcript)
            {
                events.Add($"transcript of session {number}: {transcript}");
                // Indexed before the session's end is judged, so a failed attempt's transcript is listed too (LOG 393).
                await RecordAsync(new RecordBatch(Artifacts: [new ArtifactRecord(call.Step.RunId, call.Step.StepId, call.Step.Execution, ArtifactNames.Transcript(number),
                    ArtifactNames.TranscriptType, transcript, null, false, DateTimeOffset.UtcNow)]));
            }
            await PushCommitsAsync();
            if (Resumable(result.End))
                throw new ApplicationFailureException($"the session stopped resumably: {result.Detail}", errorType: "infrastructure");
            if (result.End == SessionEnd.ModelRefused)
                throw new StepCannotAnswerException($"the model refused the step's requests, a configuration fault: {result.Detail}");

            var reports = await ReportsAsync();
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
                {
                    reportedPaths = candidate.Artifacts;
                    return candidate with { Artifacts = stored };
                }
                // An artifact that breaks its type is rejected like a report, from the same allowance of correction turns.
                var all = await ReportsAsync();
                await RecordAsync(new RecordBatch(Reports: [new ReportRecord(key, all.Count + 1, false, null, problems, DateTimeOffset.UtcNow)]));
                rejected = all.Count(r => !r.Accepted) + 1;
                if (rejected > settings.Limits.CorrectionTurns)
                    throw new StepWorkException($"the report was rejected {rejected} times; the attempt has failed: its artifacts still break their types: " +
                                                string.Join("; ", problems.Take(5)));
                message = "The engine checked the artifacts you reported against their types and found errors:\n" +
                          string.Join("\n", problems.Select(e => "- " + e)) + "\n" +
                          $"Fix the files in your output folder and call report again " +
                          $"(correction turn {rejected} of {settings.Limits.CorrectionTurns}).";
                running = null;
                continue;
            }

            if (rejected > settings.Limits.CorrectionTurns)
                throw new StepWorkException($"the report was rejected {rejected} times; the attempt has failed: " +
                                            string.Join("; ", reports.LastOrDefault(r => !r.Accepted)?.Errors ?? []));
            if (rejected > 0 && reports.Last() is { Accepted: false } last && continuations++ < settings.Limits.CorrectionTurns)
            {
                // The agent stopped after a rejection without correcting: give it the errors in the same session.
                message = $"The engine rejected your report:\n{string.Join("\n", last.Errors.Select(e => "- " + e))}\nFix what it names and call report again.";
                running = null;
                continue;
            }

            throw new StepWorkException("the agent ended without reporting" + (result.Detail is { Length: > 0 } d ? $" ({result.End}: {Trim(d)})" : ""));
        }
    }

    /// <summary>The last time the agent worker took a call for this step: a hook, a model request or a report.</summary>
    async Task<DateTimeOffset?> LastContactAsync()
    {
        var calls = (await EventsAsync()).Where(e => e.Kind.StartsWith("hook_", StringComparison.Ordinal) || e.Kind == "model").Select(e => e.At)
            .Concat((await ReportsAsync()).Select(r => r.At)).ToList();
        return calls.Count == 0 ? null : calls.Max();
    }

    /// <summary>
    /// The model requests the proxy recorded since the last session ended, when there is at least one and the model's
    /// upstream answered every one 401 or 403 (LOG 499); otherwise null. The proxy's own refusals are 404, 502 and 503,
    /// so a 401 or 403 is the upstream's. A 429 is a limit, not a configuration fault, and any accepted request means
    /// the key works.
    /// </summary>
    async Task<string?> RefusedModelRequestsAsync()
    {
        var all = await EventsAsync();
        var since = all.Select((e, i) => (e, i)).LastOrDefault(x => x.e is { Kind: "session", Data.End: not null }).i;
        var requests = all.Skip(since).Where(e => e.Kind == "model").Select(e => e.Data?.Status).ToList();
        return requests.Count > 0 && requests.All(status => status is 401 or 403)
            ? $"the model's upstream refused all {requests.Count} of the session's requests ({requests[^1]})"
            : null;
    }

    const string Interrupted ="Your previous session was interrupted. Carry on with the task from where you were.";

    /// <summary>At most this many resumes in a row without progress, and this many in all (LOG 98).</summary>
    public const int ResumesWithoutProgress = 5;

    public const int Resumes = 20;

    /// <summary>
    /// A resume is free only when the stopped session made progress: a tool call or a pushed commit (docs/04 section
    /// 3.2). Past the caps the step stops for a person, rather than resuming for ever.
    /// </summary>
    async Task CheckResumesAsync()
    {
        var all = await EventsAsync();
        var stops = new List<bool>();
        for (var i = 0; i < all.Count; i++)
        {
            if (all[i] is not { Kind: "session", Data: { Session: { } number, End: { } end } } || !Resumable(end))
                continue;
            var started = all.Take(i).LastOrDefault(e => e is { Kind: "session", Data.End: null } && e.Data.Session == number);
            var startIndex = started is null ? 0 : all.ToList().IndexOf(started);
            stops.Add(all.Skip(startIndex).Take(i - startIndex).Any(e => e.Kind is "hook_pre_tool_use" or "pushed"));
        }

        var trailing = stops.AsEnumerable().Reverse().TakeWhile(p => !p).Count();
        if (trailing >= ResumesWithoutProgress)
            throw new StepCannotAnswerException($"the agent's session stopped {trailing} times in a row without progress; a person must look");
        if (stops.Count >= Resumes)
            throw new StepCannotAnswerException($"the agent's session stopped {stops.Count} times; a person must look");
    }

    /// <summary>Whether a session that ended so is continued in a new one.</summary>
    static bool Resumable(string end) => end is SessionEnd.ModelUnreachable or SessionEnd.EngineUnreachable or SessionEnd.Lost;

    /// <summary>The current session from the record store: its number, and the message to continue it with when it ended resumably.</summary>
    async Task<(string? Session, int Number, string? Message)> LatestSessionAsync(CancellationToken? cancellationToken = null)
    {
        if ((await EventsAsync(cancellationToken)).LastOrDefault(e => e.Kind == "session")?.Data is not { Session: { } number } last)
            return (null, 0, null);
        // A session that stopped resumably is continued in a new one; one that runs, or ended otherwise, is collected again.
        return ($"{number}", number, last.End is { } end && Resumable(end) ? Interrupted : null);
    }

    /// <summary>
    /// Heartbeats, records the session's activity and pushes new commits to the hidden reference until the session ends
    /// (docs/02 section 4.3). Activity is appended at most every <see cref="AgentWorkerOptions.ActivityFlush"/> and when
    /// the session ends; entries past <see cref="ActivityCap"/> are one <c>truncated</c> entry. A new worker reads the
    /// output again from its start, and its entries keep their numbers, so the store keeps each once.
    /// </summary>
    async Task SuperviseAsync(AgentSession session, int number)
    {
        var nextPush = DateTimeOffset.UtcNow + owner.options.CommitInterval;
        var flush = owner.options.ActivityFlush ?? DefaultActivityFlush;
        var nextFlush = DateTimeOffset.UtcNow + flush;
        var pending = new List<ActivityRecord>();
        var truncated = false;

        // Activity is for display, and the transcript supersedes it: a failed write is logged and kept for the next
        // flush, never the step's failure. pending is bounded already: a session makes at most ActivityCap entries and one truncated.
        async Task FlushAsync()
        {
            nextFlush = DateTimeOffset.UtcNow + flush;
            if (pending.Count == 0)
                return;
            var appended = await owner.Records.AppendAsync(new RecordBatch(Activity: pending.ToList()), CancellationToken.None);
            if (appended.Ok)
                pending.Clear();
            else
                context.Logger.LogWarning("Could not record {Count} activity entries of {Step} session {Session}; retrying at the next flush: {Reason}: {Message}",
                    pending.Count, key, number, appended.Error!.Reason, appended.Error.Message);
        }

        while (true)
        {
            context.Heartbeat();
            var progress = Must(await runtime.GetProgressAsync(session, ct), "read the session's progress");
            foreach (var entry in progress.Activity)
                if (entry.Sequence <= ActivityCap)
                    pending.Add(new ActivityRecord(call.Step.RunId, call.Step.StepId, call.Step.Execution, number, entry.Sequence, entry.Kind, entry.CallId,
                        entry.Name, entry.Text, entry.Detail, entry.Failed, entry.At ?? DateTimeOffset.UtcNow));
                else if (!truncated)
                {
                    truncated = true;
                    pending.Add(new ActivityRecord(call.Step.RunId, call.Step.StepId, call.Step.Execution, number, int.MaxValue, ActivityKinds.Truncated,
                        null, null, null, null, false, DateTimeOffset.UtcNow));
                }

            if (progress.Finished || DateTimeOffset.UtcNow >= nextFlush)
                await FlushAsync();
            if (progress.Finished)
                return;
            if (await PastDeadlineAsync())
            {
                await FlushAsync();
                await PushCommitsAsync();
                await OutOfTimeAsync(session);
            }
            if (DateTimeOffset.UtcNow >= nextPush)
            {
                await PushCommitsAsync();
                nextPush = DateTimeOffset.UtcNow + owner.options.CommitInterval;
            }

            await Task.Delay(owner.options.PollInterval ?? TimeSpan.FromSeconds(1), ct);
        }
    }
}
