using System.Text;
using FeatureFlow.Model.Plans;
using FeatureFlow.Providers.Abstractions;
using Microsoft.Extensions.Logging;
using Temporalio.Exceptions;
using static FeatureFlow.Engine.Agent.AgentStep;

namespace FeatureFlow.Engine.Agent;

/// <summary>
/// The agent's session: starts it, continues it or attaches to it again, supervises it until it ends, and judges its end.
/// The record store's session events say which session is current, so a new worker picks up where the last left off.
/// </summary>
/// <param name="step">The step.</param>
/// <param name="task">The step as the runtime is told it.</param>
/// <param name="runtime">The step's agent runtime.</param>
/// <param name="options">How often the session is read and its activity and commits are kept.</param>
/// <param name="checkout">The checkout the agent works in.</param>
/// <param name="pushCommits">Pushes the checkout's new commits to the hidden reference.</param>
internal sealed class StepSession(AgentStep step, AgentTask task, IAgentRuntimeProvider runtime, AgentWorkerOptions options, StepCheckout checkout,
    Func<Task> pushCommits)
{
    /// <summary>How often a running session's activity is recorded, at most: at most one <c>step_changed</c> per running step per flush.</summary>
    public static readonly TimeSpan DefaultActivityFlush = TimeSpan.FromSeconds(2);

    /// <summary>The most activity entries recorded for a session; past it, one <c>truncated</c> entry, and the transcript holds the rest.</summary>
    public const int ActivityCap = 500;

    readonly StepCall call = step.Call;
    readonly AgentStepSpec spec = step.Spec;
    readonly AgentStepSettings settings = step.Settings;
    readonly string key = step.Key;
    readonly AgentPaths paths = step.Paths;
    readonly List<string> events = step.Events;
    readonly CancellationToken ct = step.Token;
    readonly SandboxHandle sandbox = checkout.Copy.Sandbox;
    readonly AgentLimits limits = new(step.Call.Timeout, step.Settings.Limits.CorrectionTurns, step.Settings.Limits.QuestionsTimeout);
    DateTimeOffset deadline = DateTimeOffset.MaxValue;

    /// <summary>The current session's number, and the session while it runs or is being collected.</summary>
    int number;
    AgentSession? running;

    /// <summary>What the next session is told when it continues the last.</summary>
    string? message;

    /// <summary>Whether the sandbox is new and holds no session to continue.</summary>
    bool fresh = !checkout.Reattached;

    /// <summary>
    /// The step's deadline, <c>limits.timeout</c> from its first attempt (default 4 hours), kept in the record store so
    /// a retry after the activity's own timeout does not start the clock again. Time spent on open questions is
    /// added to it (<see cref="PastDeadlineAsync"/>).
    /// </summary>
    async Task<DateTimeOffset> DeadlineAsync()
    {
        var limit = call.Timeout ?? AgentLimits.DefaultTimeout;
        if ((await step.EventsAsync()).FirstOrDefault(e => e.Kind == "deadline") is { } recorded)
            return recorded.At + limit;
        var now = DateTimeOffset.UtcNow;
        await step.RecordAsync(new RecordBatch(AgentEvents: [new AgentEventRecord(key, "deadline", (now + limit).ToString("O"), now)]));
        return now + limit;
    }

    /// <summary>
    /// Whether the step is out of time: past its deadline extended by the time any of its questions was open, so a
    /// slow human never fails a step. The questions are read only once the deadline itself has passed.
    /// </summary>
    async Task<bool> PastDeadlineAsync()
    {
        var now = DateTimeOffset.UtcNow;
        return now >= deadline && now >= deadline + await QuestionWaitAsync(now);
    }

    /// <summary>How long one or more of the step's questions has been open, counting overlapping questions once.</summary>
    async Task<TimeSpan> QuestionWaitAsync(DateTimeOffset now)
    {
        var opened = (await step.EventsAsync()).Where(e => e is { Kind: AgentEndpoint.QuestionOpenedEvent, Data.QuestionId: not null })
            .GroupBy(e => e.Data!.QuestionId!).ToDictionary(g => g.Key, g => g.Min(e => e.At));
        var questions = Must(await step.Records.QueryAsync<QuestionRecord>(Queries.Questions, new Dictionary<string, string> { ["step_key"] = key }, ct));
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

    /// <summary>An agent that ran out of time is a work result. Its commits are kept on the hidden reference.</summary>
    async Task OutOfTimeAsync(AgentSession? session)
    {
        if (session is not null)
            await runtime.StopAsync(session, CancellationToken.None);
        throw new StepWorkException($"the step ran out of time: its limit of {(call.Timeout ?? AgentLimits.DefaultTimeout).TotalMinutes:F0} minutes "
            + $"from {deadline - (call.Timeout ?? AgentLimits.DefaultTimeout):O}, not counting time its questions were open, has passed");
    }

    /// <summary>
    /// The first prompt: the library's reporting preamble, where the step's files are, why it runs again, the run context, and
    /// the rendered task.
    /// </summary>
    async Task<string> PromptAsync(bool interrupted)
    {
        var preamble = await PreambleAsync();
        var text = new StringBuilder();
        if (preamble is not null)
            text.Append(preamble.TrimEnd()).Append("\n\n");
        text.Append("## This step\n\n")
            .Append($"- Your working directory is the checkout of `{step.Repo.FullName}` on branch `{step.WorkBranch}`: `{paths.Checkout}`.")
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

    /// <summary>The run-context paragraph of a step with <c>planning</c>, its parts as its grant has them.</summary>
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
        var lockDocument = await step.LockAsync();
        var library = lockDocument.Libraries.FirstOrDefault(l => l.Name == settings.TaskLibrary);
        return library?.Files.TryGetValue("prompts/reporting_preamble.md", out var hash) == true ? await step.TextAsync(hash) : null;
    }

    /// <summary>Finds where the step's sessions stand: attaches to the one that runs, or says how the next one starts.</summary>
    public async Task OpenAsync()
    {
        deadline = await DeadlineAsync();
        (var session, number, message) = await LatestSessionAsync(step, ct);
        if (await PastDeadlineAsync())
            await OutOfTimeAsync(null);
        if (session is not null && message is null && checkout.Reattached)
        {
            var attached = await runtime.AttachAsync(sandbox, task with { Session = number }, ct);
            if (attached.Ok)
                running = attached.Value;
            else
                message = Interrupted;
        }
        else if (session is not null && !checkout.Reattached)
            // A new sandbox holds no session to resume: a fresh session, told the attempt was interrupted.
            message = Interrupted;

        if (message == Interrupted)
            await CheckResumesAsync();
    }

    /// <summary>
    /// Runs the session to its end, starting or continuing it first unless it runs already. An end that is resumable, or
    /// that the model's refusals caused, is thrown.
    /// </summary>
    public async Task<AgentResult> RunAsync()
    {
        if (running is null)
        {
            if (number == 0 || fresh)
            {
                number++;
                // The rendered task is stored as an artifact and its hash recorded with the attempt, so what the agent was told can be read later.
                var prompt = await PromptAsync(checkout.Interrupted || number > 1);
                var stored = Must(await step.Store.PutAsync(new MemoryStream(Encoding.UTF8.GetBytes(prompt)), ct), "store the prompt");
                events.Add($"prompt of session {number}: {stored.Id}");
                await step.EventAsync("prompt", stored.Id);
                // Indexed as it is stored, so a person reads it like any artifact.
                await step.RecordAsync(new RecordBatch(Artifacts: [new ArtifactRecord(call.Step.RunId, call.Step.StepId, call.Step.Execution,
                    ArtifactNames.Prompt(number), ArtifactNames.PromptType, stored.Id, null, false, DateTimeOffset.UtcNow)]));
                running = Must(await runtime.StartAsync(sandbox, task with { Session = number, TaskText = prompt }, limits, ct), "start the agent");
                fresh = false;
            }
            else
            {
                number++;
                running = Must(await runtime.ContinueAsync(sandbox, task with { Session = number }, limits, message!, ct), "continue the session");
            }

            await step.EventAsync("session", $"{number} started", new() { Session = number });
            // The record names the runtime instance and model each step ran on, since roles may map to different ones.
            events.Add($"session {number} started on runtime {spec.Mapping?.AgentRuntime ?? step.Providers.Instances("agent_runtime").FirstOrDefault().Name}"
                       + $" with model {spec.Mapping?.Model ?? "of the runtime"}");
        }

        await SuperviseAsync(running, number);
        var result = Must(await runtime.GetResultAsync(running, ct), "read the session's result");
        if (result.End == SessionEnd.EngineUnreachable && await LastContactAsync() is { } contact
            && DateTimeOffset.UtcNow - contact < (result.QuietWindow ?? TimeSpan.FromSeconds(60)))
            // The marker is the agent's to write: the engine believes an outage only when its own records show
            // no call from the step for as long as the client holds before it gives up.
            result = result with
            {
                End = SessionEnd.Failed,
                Detail = $"the session claimed the engine was unreachable, but the engine took a call from it at {contact:O}",
            };
        var requests = result.End is SessionEnd.Failed or SessionEnd.ModelRefused ? await ModelRequestsAsync() : [];
        if (result.End == SessionEnd.Failed && requests.Count > 0 && requests.All(Refused))
            // A runtime may print a refusal as text it does not parse: the engine's own model records decide.
            result = result with
            {
                End = SessionEnd.ModelRefused,
                Detail = $"the model's upstream refused all {requests.Count} of the session's requests ({requests[^1]})"
                    + (result.Detail is { Length: > 0 } said ? $"; the runtime said: {Trim(said)}" : ""),
            };
        await step.EventAsync("session", $"{number} ended {result.End}", new() { Session = number, End = result.End });
        if (result.Transcript is { } transcript)
        {
            events.Add($"transcript of session {number}: {transcript}");
            // Indexed before the session's end is judged, so a failed attempt's transcript is listed too.
            await step.RecordAsync(new RecordBatch(Artifacts: [new ArtifactRecord(call.Step.RunId, call.Step.StepId, call.Step.Execution,
                ArtifactNames.Transcript(number), ArtifactNames.TranscriptType, transcript, null, false, DateTimeOffset.UtcNow)]));
        }
        await pushCommits();
        if (Resumable(result.End))
            throw new ApplicationFailureException($"the session stopped resumably: {result.Detail}", errorType: "infrastructure");
        if (result.End == SessionEnd.ModelRefused)
            throw new StepCannotAnswerException(requests.Any(Refused)
                ? $"the model refused the step's requests, a configuration fault: {result.Detail}"
                : $"the engine refused the step's own token: {result.Detail}");
        return result;
    }

    /// <summary>The next <see cref="RunAsync"/> continues the session with this message.</summary>
    public void Continue(string correction)
    {
        message = correction;
        running = null;
    }

    /// <summary>Stops the step's current session, from the records alone: the step is cancelled, so its token is not used.</summary>
    public static async Task StopAsync(AgentStep step, AgentTask task, IAgentRuntimeProvider runtime, SandboxHandle sandbox)
    {
        var (session, number, _) = await LatestSessionAsync(step, CancellationToken.None);
        if (session is not null
            && (await runtime.AttachAsync(sandbox, task with { Session = Math.Max(number, 1) }, CancellationToken.None)) is { Ok: true } running)
            await runtime.StopAsync(running.Value!, CancellationToken.None);
    }

    /// <summary>The last time the agent worker took a call for this step: a hook, a model request or a report.</summary>
    async Task<DateTimeOffset?> LastContactAsync()
    {
        var calls = (await step.EventsAsync()).Where(e => e.Kind.StartsWith("hook_", StringComparison.Ordinal) || e.Kind == "model").Select(e => e.At)
            .Concat((await step.ReportsAsync()).Select(r => r.At)).ToList();
        return calls.Count == 0 ? null : calls.Max();
    }

    /// <summary>
    /// The status of each model request the proxy took since the last session ended. The proxy's own refusals among them
    /// are 404, 502 and 503, so a 401 or 403 is the upstream's. A request whose step token it does not accept is answered
    /// 401 and recorded as <see cref="AgentEndpoint.ModelTokenRefusedEvent"/>, not among them.
    /// </summary>
    async Task<List<int?>> ModelRequestsAsync()
    {
        var all = await step.EventsAsync();
        var since = all.Select((e, i) => (e, i)).LastOrDefault(x => x.e is { Kind: "session", Data.End: not null }).i;
        return all.Skip(since).Where(e => e.Kind == "model").Select(e => e.Data?.Status).ToList();
    }

    /// <summary>
    /// Whether the upstream refused the model's key. A 429 is a limit, not a configuration fault, and any accepted request
    /// means the key works.
    /// </summary>
    static bool Refused(int? status) => status is 401 or 403;

    const string Interrupted = "Your previous session was interrupted. Carry on with the task from where you were.";

    /// <summary>At most this many resumes in a row without progress, and <see cref="Resumes"/> in all.</summary>
    public const int ResumesWithoutProgress = 5;

    public const int Resumes = 20;

    /// <summary>
    /// A resume is free only when the stopped session made progress: a tool call or a pushed commit. Past the caps the step
    /// stops for a person, rather than resuming for ever.
    /// </summary>
    async Task CheckResumesAsync()
    {
        var all = await step.EventsAsync();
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
    static async Task<(string? Session, int Number, string? Message)> LatestSessionAsync(AgentStep step, CancellationToken cancellationToken)
    {
        if ((await step.EventsAsync(cancellationToken)).LastOrDefault(e => e.Kind == "session")?.Data is not { Session: { } number } last)
            return (null, 0, null);
        // A session that stopped resumably is continued in a new one; one that runs, or ended otherwise, is collected again.
        return ($"{number}", number, last.End is { } end && Resumable(end) ? Interrupted : null);
    }

    /// <summary>
    /// Records the session's activity and pushes new commits to the hidden reference until the session
    /// ends. Activity is appended at most every <see cref="AgentWorkerOptions.ActivityFlush"/> and when
    /// the session ends; entries past <see cref="ActivityCap"/> are one <c>truncated</c> entry. A new worker reads the
    /// output again from its start, and its entries keep their numbers, so the store keeps each once.
    /// </summary>
    async Task SuperviseAsync(AgentSession session, int number)
    {
        var nextPush = DateTimeOffset.UtcNow + options.CommitInterval;
        var flush = options.ActivityFlush ?? DefaultActivityFlush;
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
            var appended = await step.Records.AppendAsync(new RecordBatch(Activity: pending.ToList()), CancellationToken.None);
            if (appended.Ok)
                pending.Clear();
            else
                step.Context.Logger.LogWarning(
                    "Could not record {Count} activity entries of {Step} session {Session}; retrying at the next flush: {Reason}: {Message}",
                    pending.Count, key, number, appended.Error!.Reason, appended.Error.Message);
        }

        while (true)
        {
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
                await pushCommits();
                await OutOfTimeAsync(session);
            }
            if (DateTimeOffset.UtcNow >= nextPush)
            {
                await pushCommits();
                nextPush = DateTimeOffset.UtcNow + options.CommitInterval;
            }

            await Task.Delay(options.PollInterval ?? TimeSpan.FromSeconds(1), ct);
        }
    }
}
