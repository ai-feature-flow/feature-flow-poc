# Engine architecture

Status: draft, 2026-10-31.

This document owns the engine's components and how they run: the interpreter
on Temporal, workers, sandboxes, the agent pattern, stores, the control plane
and observability. Most of it is carried over from the first design,
which the three spikes evidenced; where it changes, the section says so.

Implementation language: .NET (`docs/10` section 1.1, Q1).

---

## 1. Components

| Component | Runs as | Responsibility | State |
|---|---|---|---|
| API service | Long-lived service | Start, query, steer and abort runs; answer decisions; authenticate and authorise; write the audit record; the inbound gateway for webhooks and chat | None of its own (uses the record store) |
| Orchestration worker | Long-lived, N replicas | Hosts the interpreter workflow and every engine action: provider calls, validation, `test.run` in a sandbox of its own, interactive sessions, version control operations on the engine's own clones (section 6) | A cache of repository clones, rebuildable |
| Agent worker | Long-lived, N replicas | Hosts the agent step's activity: creates and re-attaches its sandbox, starts and supervises agent runtimes, detects and pushes commits. **Serves the hook endpoint and the engine MCP server** for agents (RW17) | None. A sandbox outlives a worker restart |
| Sandbox | Created per step by the sandbox provider | Runs the agent runtime and its tools, or test commands, against a checkout | For the life of the step |
| Artifact store | External | Immutable, content-addressed blobs | Yes |
| Record store | External | Queryable records: runs, steps, decisions, overrides, findings ledger, evidence index, timeline, cost | Yes |
| Temporal | External | Durable execution | Yes |
| Console, CLI | Clients | Use the API only | No |

The API and workers share the provider, policy and validation libraries. They
share no process state.

### 1.1 Task queues

| Queue | Served by |
|---|---|
| `temporal.task_queue` (default `feature-flow-orchestration`) | Orchestration workers: the interpreter and every engine action |
| The same name with `-orchestration` replaced by `-agent` (default `feature-flow-agent`) | Agent workers: agent steps |

There is one agent queue (LOG 318); pools by sandbox capability are not in
version 1 (`docs/07` section 2). Pool sizing: at least one activity slot per
concurrent long step, plus headroom (Spike 1).

---

## 2. The interpreter

One Temporal workflow type runs every run, at every level. Runs differ only in
their plan.

### 2.1 The loop

```
state = { plan_revision, positions[], step_runs[], findings counts, attempts, in_flight[], waits[] (open and closed), children[] }

loop:
  ready = plan.ready(positions, state)              # pure
  if nothing ready, in flight, open or running as a child: end_run(state)

  for step in ready:
    if allowance spent: route(step, attempts_exhausted)                     # pure
    elif breakpoint set on step: open_decision(breakpoint)
    elif step is a decision: open_decision(step) or auto_resolve(step)     # pure
    else: in_flight.add(start(step))               # activity, local, or child workflow

  event = await first(in_flight, waits answered or timed out, child signals, patches, overrides)
  state = apply(state, event)                       # pure
  positions = route(event, state)                   # pure

  if history over budget: drain_then_continue_as_new(state)                # section 3
```

Everything outside `await` is a pure function of the plan and state: the
determinism boundary. No I/O, clock, randomness or unordered iteration in
workflow code; recorded histories are replayed in CI against every interpreter
change (`docs/09`).

The pure function is the interpreter's core (`FeatureFlow.Interpreter`, LOG 66),
and the state above is its state: every wait, open and closed; the child runs
its `run.child` steps started and that have not ended; and the artifacts steps
produced since the last record. What a step's activity is given (its inputs,
contract, timeout, an agent step's settings and the artifacts it consumes), what
an engine action knows of the run, what a child starts with and what a session
opens with are functions of the core too.

Inside the core, `RunCore` coordinates: it enters ready steps, applies what
happened and follows the routes. The rest is one class for each part (joins, open
waits, answers, overrides, plan patches, artifact lookup, what a step is given,
what is recorded and a few smaller ones). They share the run's plan and state
(`RunData`) and never call `RunCore` back: a part that decides something returns
it, as a join returns its outcome, and `RunCore` routes it.

The Temporal workflow (`RunWorkflow`) is the loop around it: it carries out the
core's commands (start a step's activity, start or cancel a child workflow, arm
a timer, open a session), awaits the first thing to happen, gives it back to
the core, and records what changed. It holds only what is Temporal's (section
3). It reads the core only through a listed set of the core's members and never
touches the core's state: what it saw happen outside the core (an activity's
warning, a session's or a tracker's result, a hand-over) it gives the core as a
timeline note. A person's answers and overrides are both routed by the core,
each by one function that the update's validator and handler call (`docs/04`
section 4, `docs/05` section 5). An architecture test (`ShellRuleTests`) fails
if the shell uses a core member not on the list, touches the core's state,
names an action, recovery or wait kind, spells out a wait id's prefix or reads
a wait id's spelling, or gains a field no one has said the core cannot hold. It
checks names, so it does not prove the shell holds no routing decision (LOG
382).

| Rule | Detail |
|---|---|
| Start on first completion | A ready step starts as soon as a slot frees, not when a batch finishes (Spike 3) |
| Decisions do not block | An open decision is a durable wait alongside running steps |
| Every execution is checked | The allowance and the run ceiling are checked before every start, including loop re-entry (F4) |
| How a run ends | By an `end` route; otherwise `incomplete` (F9) |
| Versioning | From version 1, every behaviour change is wrapped in a Temporal patch marker so old histories replay. Before version 1 there is no backward compatibility: a change re-records the histories it breaks and adds no marker (LOG 263). The plan schema is versioned separately |

### 2.2 Execution forms

| Form | Used for |
|---|---|
| Local (pure, in workflow code) | Decisions resolved by policy, `plan.expand` over a parameter, route evaluation, applying patches |
| Activity | Everything that touches the outside world |
| Child workflow | `run.child` |

### 2.3 Polling and events

A wait (`ci.checks`, `wait.condition`, `scm.merge` waiting for its merge) reads once per
activity attempt; while its condition is open, the activity is retried after its
delay, so a wait holds no worker slot, and an inbound event ends the delay early:
the wait reads again at once (LOG 229). In every case **events wake, reads
confirm**: an event is a hint; a read of the remote system decides.

---

## 3. Continue-as-new

Temporal histories have hard limits, so a long run periodically restarts its
workflow with its state carried over (continue-as-new).

| Measure | Value (Spike 1) |
|---|---|
| History events per step | 6.28 |
| Carried state | About 500 bytes per plan step |
| Threshold | 5,120 events, or the payload byte limit, whichever comes first |
| Plan size limit | Carried state under 1 MB: about 2,000 steps |

**Changed from the first design (review finding 6.1).** The first design
continued-as-new only when nothing was in flight and no decision was open. A
wide epic with long children and a decision open for days might never reach
that point. The new rule:

| In flight | At continue-as-new |
|---|---|
| Activities | **Drain**: stop starting new activities, let in-flight ones finish, then continue-as-new. Activities are at most hours long, and their heartbeats add no history |
| Waits (`ci.checks`, `wait.condition`, a merge's open decision) | **Do not block.** A wait may last days, so its activity is cancelled and the step returns to pending at the same execution, using no attempt. The new run starts that execution again with the same identity, so what it recorded (when it began waiting, the head it waits on) still applies, and its `timeout` and `grace` run from its first start (LOG 139, LOG 152) |
| Child runs | **Do not block.** Children are started with a parent-close policy that leaves them running; the core holds the running ones, so they are carried with its state. A child reports its end to the parent's workflow id by signal, which reaches whichever run of the parent is current; the parent then reads the child's result to confirm. A child that ends without signalling (terminated, or failed before it could) is noticed all the same: the run that started it is told by Temporal when it closes, and a later run watches the children it carried over with one activity, which a hand-over interrupts like a wait (LOG 154). The parent reads a child's artifacts from the record store's artifact index (LOG 155) |
| Open decisions | **Do not block.** Every wait, open and closed, is the core's state, carried over; a question's timer is armed again from it. Answers are Temporal Updates addressed by workflow id, which Temporal delivers to the current run. They are **accepted during the drain**: the handler only records the answer, and the hand-over waits for running handlers to finish, so the answer is in the carried state (LOG 58). The validator and the handler route an answer with the core's one routing function, so they refuse the same answers (`docs/04` section 4); an override is routed the same way, by the core's override routing (LOG 383) |
| Timers | Re-created from state in the new run |

What is carried has one path: the core's snapshot, which holds everything that
routes (the plan's patches, positions, step records, waits open and closed,
children running, steering), and what is Temporal's: child-ended and
parent-patch signals not yet given to the core, the parent's cancellation, the
timeline's record number, and the hand-over records.

Spiked in SP1 (`docs/spikes/sp1-results.md`): in 39 hand-overs, 24 with
children running and decisions open, no child's end, answer or activity was
lost. Negative controls showed that signalling a run id instead of the workflow
id, or the default parent-close policy (terminate), loses every child's end.

---

## 4. Agent steps in sandboxes

### 4.1 The pattern

The agent runtime (Claude Code, GitHub Copilot CLI, or another) runs **inside
the sandbox** with its own tools. The agent worker starts and supervises it but
does not relay its tool calls. Building the engine's own agent loop was rejected:
vendor harnesses are better and improve monthly, and hundreds of tool calls as
activities would flood history.

The workflow gives the agent worker the step's specification as the core
computed it: the rendered task, the role's tools and write access, the consumed
artifacts and the run context the core rendered (`docs/04` section 3.5). The
worker writes the first prompt from it (the library's reporting preamble, where
the step's files are, the run context, then the task) and stores the prompt as
an artifact before the runtime starts.

The runtime calls back to the engine:

| Channel | Used for |
|---|---|
| Hooks (session start, before and after each tool call, stop) | Policy on each tool call (deny writes for a read-only role, deny edits to the `.git` folder; a push needs no rule, as the agent has no remote and no credential, F5); events for the timeline; token and cost accounting; liveness |
| The engine MCP server | The agent reporting contract (`docs/04` section 3.3) |

Nothing essential depends on hooks. A runtime without them gets sandbox-enforced
write access, a post-step check of what changed, and cost from its own usage
output; the run records the coarser control. Spike 2 measured: Claude Code fired
all hooks on Windows and macOS; Copilot CLI's tool-call hooks did not fire with
a third-party model. SP3 measured Copilot
CLI with a first-party model: `PreToolUse` fired on every tool call, including
MCP tools (`docs/spikes/sp3-results.md` section 5.3).

### 4.2 Where the hook endpoint and MCP server run (RW17)

**Changed from the first design (review finding 6.7):** served by the agent
worker pool, not the API service, so an API outage does not pause every agent.
Not inside the sandbox, where the agent could reach and alter it.

| Rule | Detail |
|---|---|
| Any replica serves any step | The per-step token is signed and carries the step's policy (run, step, role, write access, allowed tools) and its agent runtime instance. A replica evaluates a hook call from the token alone: the instance's runtime reads the call as a tool class, the policy decides on classes, and a denial is answered in the runtime's own form, which the hook command applies (LOG 444) |
| State | Events, cost and questions are written to the record store; nothing is kept in replica memory |
| The client in the sandbox | A local stdio MCP server that serves the engine tools to the runtime and forwards each call to a replica, moving to another replica on any connection error (LOG 59) |
| Questions | The client assigns each question's id. `ask_human` signals the run to open a question decision, idempotently by that id, then waits on the record store for the answer. A worker restart breaks the connection; the client reconnects to another replica, which resumes the same question. Spiked in SP2 (`docs/spikes/sp2-results.md`): answers survived rolling restarts, a full outage and a 20-minute wait |
| Unreachable is not denied | The hook command and the client in the sandbox retry and hold the call for a bounded time, then stop the session in a resumable state, classified as infrastructure; the hook command does so in the step's runtime's own way, and blocks the call where it has none (LOG 444). Neither returns an infrastructure error to the agent: SP2 showed an agent given one improvises a result and reports success (LOG 60; risk R19, re-tested in SP2) |

### 4.3 Resume, commits and pushes

| Rule | Detail |
|---|---|
| The sandbox outlives the worker | A new worker re-attaches by the step's idempotency key. A worker deploy costs the agent nothing |
| Resume from durable state only | Sandbox handle, session reference and last pushed commit are in workflow state or the record store |
| Commands are started and polled | A long command survives a worker restart; the new worker re-attaches to it by handle (risk R18) |
| Commit detection | About every 30 seconds, the worker asks the VCS provider whether the working copy moved; if so it fetches the commits (as a bundle copied out of the sandbox), unpacks the bundle into a temporary bare repository on the agent worker, and pushes from it with the engine's identity to the hidden work-in-progress reference. No working tree and no cached clone are needed |
| Branch moves once | On success, the work branch moves to the final commit |
| Sandbox lost | A new sandbox from the hidden reference, with a fresh session |
| Graceful shutdown | A worker stopping deliberately finishes its heartbeat and releases its slots, so only a crash costs a heartbeat timeout. Spike 1 measured 87.4 seconds from a kill to progress, almost all of it detection |

### 4.4 Windows

The engine itself runs on Windows, macOS or Linux containers. Windows-only
repositories need a Windows sandbox provider, which is not in version 1; a
Windows tier can be delegated to CI.

---

## 5. Stores

| Store | Holds | Technology by profile |
|---|---|---|
| Temporal state | References and small summaries only: plan revision, positions, step outcomes and outputs, the `findings` counts (`docs/03` section 5.3), attempts. The run's library snapshot is read into history once per history, at run start and after each continue-as-new (LOG 83) | Temporal |
| Artifact store | Every artifact, every plan revision, rendered tasks, transcripts, logs, library content | Local filesystem; S3 or an S3 API store such as MinIO |
| Record store | Runs, step runs, decisions, overrides, the findings ledger, the artifact index, the timeline, cost; for the console, each step's attempt counters (step states), each pull request as last read, and the registered repositories (LOG 527) | SQLite; Postgres |

The **artifact index** in the record store lists what a run stored, one record per
run, step, execution and name, with its reference: declared artifacts; evidence
(`evidence:<type>`); each agent session's prompt and transcript (`prompt:<n>` and
`transcript:<n>`, indexed by the agent activity as each is stored, a failed
attempt's included); and each accepted plan revision (`plan_revision`, under no
step, its revision as the execution; LOG 393, 404). A root run also has what it
was started with (`run_start`) and its state when it ended (`run_state`), which
a restart begins from and the API does not list. A parent run consumes a
child's declared artifacts and evidence, never its prompts, transcripts or plan
revisions. A person reads a run's own index through the API (section 7); a
child's is read through the child (LOG 325 as amended).

| Rule | Detail |
|---|---|
| Reads | The console and API read the record store, never Temporal queries |
| Payloads | Never transcripts, diffs, code or secrets in workflow state; a pluggable payload codec for organisations that encrypt payloads (`aes_gcm`, LOG 284) |
| Git is not a store | Publishing artifacts to a repository for people to read is an action (`artifact.publish`) |
| Tenancy | One organisation per installation; `org_id` in record store keys from the start |
| Record kinds | Each kind is declared once, with its table, key, write rule and change, and each named query over it (`RecordKinds`, `RecordQueries`; `docs/06` section 3.12). The one SQL record store reads the declarations; a new kind is a batch list, a declaration and, for a new table, a schema script |
| Recovery | Database backups and object store versioning; a reconcile job rebuilds the run index from Temporal (the hosts' `reconcile` command, run after a restore, LOG 285) |

---

## 6. Engine-side version control

**New (review finding 6.8).** `scm.catch_up` and `scm.merge` need a clone
that is not an agent's sandbox.

| Rule | Detail |
|---|---|
| Where | Each orchestration worker process keeps its own cache of clones per repository on local disk, in a folder of its own under the configured root, so processes never share a clone and need no lock between them (LOG 147). The remote is the truth; a lost cache is re-cloned |
| How | Each operation fetches into the process's bare clone, builds any merge there without a working tree (`git merge-tree`), and pushes with an expected old revision, so the remote refuses it if anything moved. Operations are idempotent: a retry finds the merge already present |
| Credentials | The engine's identity, from the credential broker, for the duration of the operation |

---

## 7. Control plane

| Topic | Design |
|---|---|
| Transport | Decisions, overrides and patches from people arrive as Temporal **Updates**, each carrying the decision or step id and the plan revision it applies to; the update validator rejects stale or invalid requests. Child reports and inbound events arrive as **Signals**, which only wake the run |
| API records | Every request and response body is a record of `FeatureFlow.Api.Contracts`, a project that references nothing, so the CLI sends and reads the same records (LOG 388). JSON is snake_case, enum values included (`patch_approval`); required properties, nullability and number types are enforced. A body is read after authentication: one that is not JSON, lacks a required property, has a value of the wrong type or names a property the record does not have (an `actor` among them, F8) is refused 400 (LOG 407). Store records are never responses: each is mapped to a view record. Every refusal is `{ "error": "<message>" }`, with `errors`, a list, only where a check finds several things wrong (a person's answer artifacts, LOG 529); `errors` is not written otherwise, so other refusals are unchanged (LOG 527), and `confirm` only where the person may go on by confirming what the action would skip or cancel (`docs/05` section 5). A person's reason (answers, aborts, overrides, a session's submission and abandonment) is at most 4,096 bytes of UTF-8 and a longer one is refused 400, since it is carried in the run's state and its context (LOG 432); it is optional except for a choice the wait names in `reason_required`, an abort, a library override, a grant beyond the hard ceiling (`docs/05` section 5, LOG 502), and a `go_to` or `replan` override, since each cancels the work in flight (LOG 572). An `instruct` override's `change.text` is required and at most 4,096 bytes of UTF-8, refused 400 otherwise, as a reason is (LOG 573) |
| OpenAPI | The OpenAPI 3.1 document is generated by ASP.NET Core from each route's metadata (operation id, body, responses and refusals), served unauthenticated at `GET /openapi.json`, and committed at `src/FeatureFlow.Api/openapi.json` for generated clients. Every operation it describes requires the `bearer` security scheme (HTTP, `Authorization: Bearer <token>`), added by a document transformer. A default-suite test (`OpenApiTests`) holds the committed file to the generated document (`FF_WRITE_OPENAPI=1` rewrites it; a merge conflict in it is resolved by regenerating) and every mapped route to a description (LOG 390). The inbound and console routes are not described |
| Routes | Runs: `POST /runs` (refused with 400 when check 18 or 38 of `docs/09` would refuse the run: a required parameter not bound, a literal of the wrong type, or several repositories for a template that delivers one, each named; LOG 495. Its `tracker_issue` becomes `run.tracker_issue`; for a template that names a `metadata.tracker_parameter` (`docs/03` section 1), the run's tracker issue is that parameter's value instead, and a `tracker_issue` that differs from it is refused 400 naming both; LOG 501. When Temporal does not take the start, the run is recorded `failed` with the reason, and the answer is 503 with the run's id and that reason. Answered 409, naming each, when a repository's default branch is unprotected and the request does not say `accept_unprotected`: check 24 of `docs/09`), `GET /runs`, `GET /runs/{id}` (`after`: the timeline after a record number), `POST /runs/{id}/answers`, `/abort` and `/overrides` (`docs/05` section 5), `POST /runs/{id}/grants` (`docs/05` section 3.4), `POST /runs/{id}/restart` (`step_id`, or none for the first step; `accept_unprotected` and its 409 as for `POST /runs`; `skips` and the 409 that asks for it, `docs/05` section 5; the new run's id. Any other refusal is 400), `GET /runs/{id}/tree`, `GET /runs/{id}/findings` and `GET /runs/{id}/findings/{finding}`. Repositories: `GET` and `POST /repositories`. Sessions (`docs/04` section 4.4): `GET /runs/{id}/sessions`, `GET /sessions/{sid}`, `GET` and `POST /sessions/{sid}/checks`, `POST /sessions/{sid}/submit` and `/abandon`; a session names the command that opens it locally (`open_command`, `ff session fetch <sid> --out .ff-session`; LOG 532). The rows below describe the rest; `src/FeatureFlow.Api/openapi.json` gives every body. Unauthenticated: `/openapi.json`, `/inbound/events/{source}` and `/inbound/chat/{source}` (the inbound gateway, section 1), and `/console` |
| Events | `GET /events` streams change notifications as server-sent events (`text/event-stream`; G8) to any authenticated caller, each frame only for a run the caller views (LOG 399). A frame is `event: run_changed`, `wait_opened`, `wait_closed` or `step_changed`, and `data:` a `ChangeEvent` (`sequence`, `run_id`, `kind`, `wait_id`, `updated_at`, `step_id`): ids, not content, so the client re-reads the run, its attention list or, for `step_changed`, the step's page. A batch appending a step's live activity raises one `step_changed` per step and no `run_changed`; the session's transcript, once indexed, raises `run_changed` (LOG 546). A finding event raises `run_changed` and `step_changed` for the step that wrote it (a `findings.record` or `findings.triage` step); an agent event (a hook decision, model usage, a staged or withdrawn patch) raises `step_changed` for the run and step of its key when the key is `<run>/<step>/<n>`, and nothing for a session's key (`session/<id>`). One `step_changed` per run and step per batch (LOG 577). One `ChangeFeed` per API process reads the record store's changes (`docs/06` section 3.12) every `ApiServices.EventPoll` (1 s), never memory shared with the workers, and gives each to every subscriber's channel of 256 frames; a subscriber whose channel is full is closed, and its client reconnects (LOG 398). The feed keeps the repositories of the 4,096 runs it most recently filtered. The stream starts with `retry: 3000` and holds only changes read after it opened: the feed keeps no past changes, so a client re-reads everything each time it connects. A comment line `: ping` is sent every `ApiServices.EventHeartbeat` (15 s). Responses carry `Cache-Control: no-store` and `X-Accel-Buffering: no` so proxies do not buffer them. `EventSource` cannot send an `Authorization` header, so a browser client reads the stream with `fetch` and parses the frames itself (the document describes the frame's data, not the stream); no token goes in the query string. The poll interval, heartbeat and clock (`ApiServices.Time`) are set by the host, not by configuration files. Neither B1 nor B2 adds a frame kind: a batch writing findings, finding events, step states or pull request records raises `run_changed` for its run, so a finding's triage or a step's counters reach an open page; registering a repository raises nothing, as it is no run's (LOG 527) |
| Artifacts | For a viewer of the run: `GET /runs/{id}/artifacts` lists the run's own artifact index (section 5), each with its kind (`artifact`, `evidence`, `transcript`, `prompt`, `plan_revision`); `GET /runs/{id}/artifacts/{reference}` reads one the index holds, or one a wait of the run names as consumed, such as the parent's contract a child's gate ratifies (LOG 394). Anything else, a child's own included, is 404. `GET /runs/{id}/artifacts/{reference}/document`, under the same rule, reads it as an `ArtifactDocument`: its format (`yaml`, `json`, `markdown`, `text`) from the type the run's lock declares for it, else from what the text shows; YAML and JSON as `data`, JSON text; Markdown as `body`, with its front matter as `data`; content that is not UTF-8 text is 415 (LOG 529). `GET /runs/{id}/artifacts/{reference}/turns`, under the same rule, reads an agent session's transcript as `TranscriptTurns`, one shape for every runtime (Copilot CLI's JSON-lines events, Claude Code's stream-json): runtime, model, start, duration, tool and model calls, tokens, the turns in order (`prompt`, `message`, `reasoning`, `tool` with its name, summary, arguments and output, `notice`, `error`, `result`, each with its time where the runtime records one and whether it failed), and the event types it holds but does not show, counted; text that holds no runtime's events is 415 (LOG 543) |
| Activity | `GET /runs/{id}/steps/{step}/activity?execution=N`, for a viewer of the run: an agent step's sessions as they run, as a `StepActivity`: `execution` (the one shown, the latest unless `N` names one), `executions` (every execution of the step that indexed a `prompt:<n>`, so only agent executions) and `sessions`, each the union of the execution's `prompt:<n>`, `transcript:<n>` and recorded activity. A session is `source: transcript` with its `transcript_ref` and the transcript's turns (as `/turns`) once its transcript is indexed and readable, else `source: live` with turns from its activity records: messages, reasoning, notices and errors as turns of their kind, a tool call's start and finish matched by call id as one `tool` turn whose `output` stays null until it finishes (a finished call's is never null), a finish with no start as a turn of its own, and the cap's marker as a notice; `truncated` says the cap was reached. A step the run has neither recorded on its timeline nor planned is 404, as is an `N` that is not one of its agent executions; a step with none yet answers execution 0 and no sessions (LOG 546). Each read, made again on every `step_changed`, reads and parses the execution's stored transcripts afresh, earlier sessions' included: cheap at today's sizes, and not cached (amended after review R5) |
| Step detail | `GET /runs/{id}/steps/{step}`, for a viewer of the run: one read for a step's page, as a `StepDetail`; 404 for a step the run has neither recorded on its timeline nor planned. `executions`, oldest first, one per `started` entry and any execution the artifact index holds, each with its start, end (the first end kind: `completed`, `auto_resolved`, `attempt_failed`, `retried`, `exhausted`, `escalated`, `cancelled`, `interrupted`), `outcome`, `then` (the step the run entered next), its artifacts, its agent sessions (`prompt:<n>`, `transcript:<n>`), its report tool calls and its questions. `waits`, the step's waits as `GET /runs/{id}` gives them, open first. `finding_steps`: the step and the action steps in its innermost group that consume an artifact it produces (`assess` → `record`; `triage` → `apply_triage`, `tests_added`; `verify_fix` → `record_fixes`; `person_triage` → `apply_person_triage`, `tests_added`), since engine actions, not agents, write the ledger. `findings`: the run's own ledger entries whose history names a finding step or whose source is the step, in ledger order. `events`, oldest first: timeline entries, agent events, overrides on the step, delivered or refused answers to its waits, and finding events of its finding steps (text `<title>: <state>[: <reason>]`, with the finding id), each with its source. `staged_patch`: while the latest execution runs, its last `patch_staged` unless a `patch_withdrawn` follows (target `self` or `parent`, revision, the patch). `agent_now`: while the latest execution runs, what its agent is doing: the tool call it waits on, else its latest turn; when it was last active (its activity, hook calls and answered model requests); and how many model requests have failed in a row, with the latest error. `instructions`: the applied `instruct` overrides the step's next prompt reads, as the core keeps them: each is numbered by the execution current when it was given (the last `started`, `skipped` or `entered` before it) and kept while that number is at least the last success-class execution's, so one given while an execution runs outlasts that execution's success (LOG 576, 582). The findings' histories are read in one query of the run's finding events (LOG 583). Activity keeps its own route, since turns are heavy |
| Review report | `GET /runs/{id}/review`, for a viewer of the run, as a `ReviewReport`: the run's title and pull requests; `passes`, oldest first, the last being the current review. A review step is a `for_each` step one of whose branches holds an agent step producing `findings_report`; a pass is one `entered` entry of a review step, ending at the step's first end entry before the next. Each pass lists its angles (the branch's `for_each` item, else the group label), each with its reviewer step and the last `findings_report` of a reviewer execution that started inside the pass, by timeline sequence: execution, `verdict` and `checked` from the report's `summary` (null and empty for a report without one, `docs/08` section 6.2), findings and blocking findings in the report, and the report's reference; an angle with no report in the pass has nulls. `findings`: the run's own ledger, each with the pass whose window holds its first `raised` event and the latest `triaged` event's reason, actor and time; those raised by an external source are listed apart under `external`. `trace`: the run's latest `trace_report` (traced, and each requirement with its tests and gaps), else null. `note` says why a run has no review ("this run has no review step", "the review has not started", "this run has no plan to read its review from"), with empty lists; a child's report is read on the child (LOG 578) |
| Actions on a step | `GET /runs/{id}/actions`, for a viewer of the run, as a `RunActionsView`: the override keys used on a step (`breakpoint`, `skip`, `grant_attempts`, `go_to`, `replan`, `amend`, `change_role`, `instruct`) that the caller would be refused now, each with the refusal's own words: `refused` for every step, and each step's own, with the outcomes a skip of it may choose. The caller's roles are the API's to say. The rest the API asks the run's workflow (the `steering` query), because the records do not hold everything the run decides from. A run that has ended is not asked: every key is refused, "the run has ended". One that does not answer within 5 s, as when its worker is down, refuses every key and says so, since an override would not reach it either |
| Policy in force | `GET /runs/{id}/policy`, for a viewer of the run, as a `RunPolicyView`: each decision type of the plan (a decision step's type, and an action step's gate type such as `ticket.merge_action`) with its steps, who may answer (`Approval.For` in the run's team scope, `admin` added wherever `steerer` is), how many, whether it may be answered automatically (for a plan approval, by the organisation's `planning.levels` now), and whether the rule comes from the organisation, a library or the default; every override key, variants included, with its roles and whether the caller may use it (`yours`), but `answer` and `answer_question`, which have no roles because the decisions' rules say who answers (LOG 584); and the attempt limits, null where the engine applies its own default. Library rules are those of the run's locked libraries, as answers are checked (LOG 578) |
| Plan | `GET /runs/{id}/plan`, for a viewer of the run: the run's latest `plan_revision` rebuilt with its tree's library lock, as its readable form (`docs/09` section 4.4) and as steps with their form, outcomes and routes, status from the timeline and open waits, breakpoint and skip (LOG 404). A run that has recorded no revision yet answers 204 with no body: nothing to show is not a refusal, so the console logs no error and `ff run plan` says so (LOG 493). `groups` are the plan's fragment uses (id the use's id) and the branches of its `for_each`, `parallel` and chain steps (`<step>#<index>`, labelled by the `for_each` item), each step's `parent` its innermost group; each step carries its counters from the step states (`executions`, `attempts_used`, `attempts_allowed` including grants, `attempts_granted`), the child run it started (`child_run_id`), its last timeline entry (`changed_at`), and its `with` and `limits` as written in the plan (block YAML, null where the step gives none), and each outcome the artifact names it `produces` (LOG 538). `?proposed={wait}` answers the plan as an open patch approval's patch would make it: the next revision, each step marked `added`, `changed` (including as written) or `removed` (kept where it stood); 404 for no such open wait, 409 for a patch that does not apply (LOG 530). `?staged={step}` answers, alike, the plan as the patch the step's running agent has staged would make it: 404 when its latest execution has ended, nothing is staged, or the patch targets the parent run; 409 when it does not apply (LOG 576). Both `?proposed=` and `?staged=` is 400: each names a plan of its own (LOG 585) |
| Run tree | `GET /runs/{id}/tree`, for a viewer of the run: the tree from the topmost ancestor the caller views, so a link to a child shows its project. Each node is the run's view, its plan as `/plan` gives it or `plan_note` saying why it has none, its open waits (as on the run page), and the children the caller views, by start. The tree's plan revisions come from one read of the root's artifact index; loaded plans are kept by lock and revision artifact, both content-addressed (LOG 530) |
| Run list | `GET /runs?page=N`: whole run trees. Page 1, the default, has every tree whose root is `starting` or `running`, then the 50 finished trees whose roots were updated last; each later page has the 50 before those, and `more` says whether another follows. A page leaves out the runs the caller does not view, so it may be short. Every kind of record is read once for all the runs of the page, so the number of record store queries does not grow with them. Each run's view with its level, parent step, tracker issue and title (the issue's, read once by the engine; else none), start, and pull request links. The root of a `starting` or `running` tree also counts, across the tree's active runs the caller views, its current steps (`current_steps`: those running, retrying or waiting, leaving out container and `run.child` steps, as the console's tree does; LOG 539), how many are `running`, and its waits that need the caller (`needs_you`, `/attention`'s rule); other rows carry none (LOG 530). Runs recorded before B1 have no level, start, title or counters, and show the run id and "–" (LOG 537) |
| Findings | `GET /runs/{id}/findings` gives each finding's state and content with its run, whether it `needs_person` (the rule `findings.triage` applies, held in `FindingsLedger`), the person who `decided_by_person`, what raised it (`raised_by`: step, the review angle of its `for_each` branch, source), whether it may be marked fixed (`can_mark_fixed`, else `mark_fixed_refusal`), its re-raises and fixes. `GET /runs/{id}/findings/{finding}` adds its history, oldest first (LOG 529) |
| Repositories | `GET /repositories`, for anyone signed in: every registered repository, and, marked `registered: false`, those named by runs the caller views. `POST /repositories` `{ "github": "owner/name" }` (or a `https://github.com/...` URL) registers one for anyone signed in, with no role (the product owner's decision, LOG 532), after the code host finds it and its default branch: 201, 400 if not found or not a GitHub name, 409 if registered already, in any case; `{ "path": ... }` is refused 400 until local Git (E5) |
| Templates | `GET /templates`, for any authenticated caller (LOG 400): each organisation library's entrypoints (`docs/08` section 2) with the template's parameters, and the libraries that could not be read with why. A literal default is given as JSON text (`default`), the form `POST /runs` takes; an `{ expr: ... }` default is evaluated at run start, so it is given as `default_expression` with `default` null. `tracker_parameter` names the parameter whose value is the run's tracker issue, when the template declares one, so a start form does not ask for the tracker issue separately (LOG 501) |
| Authentication | People: OIDC against the organisation's identity provider; a local token in the solo profile, or no sign-in at all there (`api.auth.mode: none`, every request the configured actor, on loopback only, with requests a page of another site could make refused 403: `docs/07` section 2, LOG 333, 457, 469). Automation: an identity-provider token (`oidc`), or the local token. Agents: the signed per-step token (section 4.2). Planned (`docs/12` R2): authenticators chosen from a set the host registers, so a distribution or fork may add its own (`docs/00` P13); browser sign-in for the console with authorisation code and PKCE against a public client, its settings read from an unauthenticated `GET /console/config` |
| Console | A TypeScript single-page application (Preact, built with Vite; sources in `src/FeatureFlow.Console`), built by `dotnet build` and embedded in the API host as hashed assets, served at `/console` from the same origin: the page revalidated on every load, the assets cached for a year; a content security policy with Trusted Types (LOG 452 to 456). A top bar (Needs me with its count, Runs, Start a run, Templates and Settings greyed, the actor, a light or Nord dark theme, and on the workspace a right-pane toggle); theme and pane widths are kept per browser (LOG 533). Routes: `#/` and `#/needs` Needs me, `#/runs`, `#/start`, and the workspace of a run tree: `#/runs/{run}` (a child shows its root's tree with the child selected), `#/runs/{tree}/steps/{run}/{step}`, `#/runs/{tree}/waits/{run}/{wait}` (the step selected and its decision open; the form a Slack decision links), `#/runs/{tree}/artifacts/{run}/{ref}`, and `#/own/{run}` with the same suffixes (the run as the root of its own tree, which the tree's ↗ opens; LOG 541); slice 1's run and artifact links still open (LOG 463, 533). **Needs me** lists the open waits the person may answer, oldest first, filtered by kind, with each wait's path; a question is answered in place, anything else opens its decision; recent answers are folded below (LOG 536). **Runs** lists run trees, searched and filtered in the page (LOG 536): every active tree and the latest finished ones, with **Show older runs** reading the next page; a search is of the runs read so far, and the list is read again at most every 2 seconds however often runs change. The **workspace** (LOG 534) has the tree on the left (`GET /runs/{id}/tree`: groups, child runs under the step that started them, placeholders for parts not yet planned, markers for running, needs-you and breakpoints, `used/budget`, pills that step through what needs you, runs or is in trouble, Follow current), the selected run, group or step in the middle (a run's facts, what needs you in tree order and the progress of the runs under it, Run actions with abort and history; a step's path, why it waits, its counters, Overview, Activity, Artifacts, Findings and Events tabs; Activity shows an agent step's sessions as transcript turns, live while a session runs, with an execution picker, stick-to-bottom scrolling and the current tool call marked, and opens first for a running agent step; LOG 547), and a viewer on the right (a preview tab and pinned tabs; YAML and JSON as tables through the document route). Each kind of decision, and for a gate each `view` its decision type may name (`docs/05` section 4), opens its own **popup** with the answers and comment at the top (intervention, triage, spec approval, merge, patch approval with the proposed plan, breakpoint, question, planning session); the forms block only what the API refuses, so a reason is needed only where the API needs one (`docs/05` section 5); a triage is built from fields and sent as YAML, as the artifact its step produces, with a warning, not a block, while a finding is undecided or where **Mark fixed** may be refused; Steer and Edit step are in a step's detail, each with its consequence and a reason, and disabled with the API's reason where `GET /runs/{id}/actions` gives one; Edit step starts from the step's current `with` or `limits`, since an amend's `set` replaces the field whole (LOG 535, 538). A breakpoint set from the tree's margin also offers a reason (LOG 541). An agent step's **Overview** starts with the summary of the accepted report of the execution in view (the latest, or the one picked), or, while the agent works, a line with what it is doing and when it was last active, and under it any model requests failing in a row with the latest error. B2 adds to the **step page**, which reads `GET /runs/{id}/steps/{step}` (and `GET /runs/{id}/actions` for Steer and Edit step): a **Findings** tab (the step's findings with severity, blocking, ledger state and the last finding event at the step, "Here"; a link to the run's ledger opens the review report) and an **Events** tab (every source merged, newest first, filtered by source with a count each), both text only; and on a running step a **staged patch** card (target, revision, the agent's reason, the operations, the document folded, and for a `self` patch "Show the plan as it would become" from `?staged=`); and, while any are pending, the instructions for the next attempt, each with who gave it and when, as text, "until the step next succeeds" (LOG 582). **Steer** gains Go to a step… and Re-plan… on a live run: the intervention's grouped step picker (re-plan offers only the steps the engine would re-plan from; go to shows a refused step with its reason), clean up, a consequence listing every step running, retrying, interrupted or waiting, the child runs they started, and the parallels and chains holding them, stopped without deciding their joins, that will be cancelled, saying the reason is given to the target only when it is an agent step, and a required reason; after Apply the popup shows the engine's reply naming what it cancelled. **Edit step** gains "Edit prompt (adds instructions)" (`instruct`; LOG 573), instructions for the next attempt, with a preview of where the text goes in the prompt and a note on a protected step; the console sends `instruct` and the API adds the protected variant the caller holds (LOG 581). The **review report** (`#/runs/{tree}/review` for the run named, `#/runs/{tree}/review/{run}` for another run of the tree, and both under `#/own/`) shows the passes, the current pass's angles with verdict, what was checked, findings and blocking findings, "not recorded" for a report with no summary; the findings with state, the pass and angle that raised them and the latest reason with who and when; external review; the trace; earlier passes folded; and pull request links. It opens from the merge popup's Open review report (in the tree the popup was opened in, else as the run's own tree) and the run header's Review report ⧉, in a window of its own named per run, so it sits beside the pull request and keeps the tab's sign-in (LOG 579). Run actions → **Restart from a step…** and **Re-run…** start a new run from an ended one and open it; they are disabled with the reason where the run cannot be restarted, and the two runs link to each other. Run actions → **Policy in force** opens a popup of `GET /runs/{id}/policy`: decisions, overrides and attempt limits, a null limit reading "set by the engine". The merge popup's trace is the run's or its nearest ancestor's `trace_report`, a ticket's own included (LOG 575, 580). `stalled` and `stuck` are shown as status, not as decisions. API data reaches the page only as text, and only `https:` URLs from the API become links (LOG 460, 533). Change notifications come over `GET /events`, read with `fetch` so the bearer token is sent, and are followed by re-reads: the workspace reads its tree again on a frame for any run in it (LOG 459, 534), a step's Activity on its `step_changed` (LOG 547), and the step page on `run_changed` for its run, which a finding event raises, and `step_changed` for the step itself, which its agent's events raise, so a finding recorded or triaged and a patch staged or withdrawn reach an open page; it reads at most once every 2 s, the last change always read, since an agent raises frames several times a second (LOG 576, 577, 583); the review report reads again on `run_changed`. With `api.auth.mode: none` there is no sign-in; otherwise the person pastes a token (LOG 458). It uses the API only (section 1) |
| Authorisation | The API evaluates organisation policy (`docs/05`) and writes the record before sending the update; the workflow trusts the API. A caller who does not view a run is answered 404 on every route of the run, reads and writes (answers, abort, overrides, grants, sessions) alike, so a route does not reveal that the run exists. Only the API and workers can reach the Temporal namespace |
| What needs a person | `GET /attention` lists, oldest first, every open wait the caller may answer now, across runs: the record store's open waits of `starting` and `running` runs (`open_waits`, `docs/06` section 3.12), less the engine's status waits (`stalled`, `stuck`), those of runs the caller does not view, those the answer rule (`docs/05` section 3.2) refuses the caller, and a `min_count` decision the caller has already answered while it waits for others. Each item gives the wait's `path`, the runs from the root the caller views to the wait's run's parent; `recent` gives the caller's last 10 answers of the past 7 days on runs it views, newest first, each once as its latest record (LOG 530, 536). `GET /me` names the caller: actor, channel (`api`, `chat`), identity-provider groups (none for the local token), its organisation-wide roles, and its roles in each team where it holds any |
| The run page | `GET /runs/{id}` is one document per run (LOG 396): the run, with the run it restarts (`restarted_from`) and the one that restarts it (`restarted_as`); every wait, open first, then closed ones most recently closed first, each with `can_answer` (the same rule as the answer route), `min_count` (how many people must answer it the same way: 1 where the rule sets none, and for a closed wait), for an open `min_count` decision who has answered each way (`progress`), and for a closed one the answer that closed it; the timeline; the children; every answer and override as recorded (`sent`, `pending: ...`, the run's reply, `refused: ...`); and `overrides_allowed`, the override keys the caller may use on the run, `abort` included, and `grant_role` for an administrator, answering and recovery excluded (a wait's `can_answer` says those) (LOG 417). B1 adds the run's pull requests in full as last read (state, size, files, checks, approvals, the step that read it), its `inputs` (the latest revision's parameters) and its `current_steps` with its active descendants' (LOG 530); and on each wait, as the API computes them, a plain-text `title` and one-line `summary` by the wait's kind and `view` (the screen its decision type names in the run's locked libraries, or null; `docs/05` section 4), for an intervention its `cause` (step, outcome, reason, what the step last said, attempts used and allowed, every time it was sent back and by whom, the grants people gave it, and `likely_to_repeat` when the last two were sent back alike), for a patch approval its `patch`, for a gate on the `merge` view the `pull_request` its step last read, for a gate with a planning session its `session_id`, and on an open gate each consumed artifact's `type` and `changes` (LOG 528, 529). An answer's role check runs first, so a caller who may not answer is refused 403 before any artifact is stored or checked (LOG 540); then its artifacts are checked against the type the decision step produces for that outcome before it is delivered: a bad one is refused 400 with `errors` and nothing is delivered; a type validator this API does not offer is left to the engine (LOG 529) |
| Library reads | Whatever concerns a run (answers, `/attention`, `can_answer`, the policy in force) uses the decision types of the libraries in the run's lock, so a library's source is not contacted (`docs/05` section 8). Where the run has no lock, or a locked library or its decision types do not load, an answer a library could govern is refused with a 409 and `can_answer` is false. `GET /templates` reads the organisation's libraries, at most once a minute per API process (LOG 395) |
| Actor | Always from the authenticated identity, never the request body (F8) |
| Chat | A chat client is an API client. Its user is mapped to an identity-provider identity; approval rules say which decision types may be answered from chat |
| Temporal unavailable | Runs are never failed because the platform is down. Planned (`docs/12` R4): hosts that retry at startup until Temporal and the stores are ready, and a platform status route |

---

## 8. Observability and cost

| Area | Design |
|---|---|
| Standard | OpenTelemetry traces, metrics and logs, with a configurable exporter |
| Traces | One trace per run; spans per step, activity and provider call |
| Provider calls | Wrapped by a decorator that adds spans, timeouts (by provider type) and error classification (LOG 303, 304) |
| Metrics | Step duration, attempts, infrastructure retries, schedule-to-start latency per queue, tokens and cost, findings by severity, decision wait time, sandbox start time. Not exported in version 1 (LOG 305) |
| Stuck runs | A periodic check: the record store names runs without progress, Temporal's pending work says why. A provider failing is `stalled`, nothing alive is `stuck`; each shows as an open wait and is notified, then `resumed` (LOG 306, 307) |
| Cost | Tokens, model and compute time recorded per step from version 1, from hooks or the runtime's usage output, and from the model proxy where there is one. Budgets are not in version 1 |
| Logs | Secrets scrubbed at the logging layer; transcripts are artifacts, not logs |

---

## 9. Data flows

### 9.1 One ticket

```mermaid
sequenceDiagram
    participant P as Person
    participant A as API
    participant W as Interpreter
    participant AW as Agent worker
    participant S as Sandbox
    participant G as Code host

    P->>A: start run (template, ticket, repository)
    A->>W: start workflow
    W->>W: validate plan, providers, effective policy
    W->>AW: agent step (implementer)
    AW->>S: create sandbox, check out work branch, start runtime
    S->>AW: hooks and engine tools (per-step token)
    loop about every 30 s
      AW->>G: push new commits to hidden reference
    end
    S->>AW: report(outcome, summary, artifacts)
    AW->>G: move work branch to final commit
    W->>AW: test.run (evidence)
    W->>AW: agent step (reviewer, read-only) then findings.record
    W->>W: route on findings.open_blocking
    W->>A: open decision (merge approval), notify
    P->>A: approve
    A->>W: update(answer)
    W->>W: scm.catch_up, re-test if changed, scm.merge (orchestration worker)
    W->>A: run ends (end route reached)
```

### 9.2 An epic

1. The epic's planner writes a ticket list; `plan.expand` adds one `run.child`
   per ticket to a `parallel`.
2. Tickets run, at most `max_concurrency` at once, each on its own branch from
   the epic branch, and each only once the tickets it depends on have merged
   into it.
3. When every ticket has ended, the epic reviews its branch against its parent,
   with the tickets' ledgers as prior findings, then traces its requirements and
   merges as its workflow says.

### 9.3 A project delivering to the default branch

The project runs epics as children, the way an epic runs tickets. Its final
merge into `main` is, by default, a person's decision: they approve the
`project.merge_action` decision and the engine merges, or they merge on the code
host and the engine detects it (F1; `docs/04` section 4.5). `delivery.report` then states which
repositories merged.

---

## 10. Open questions

None that block the next documents. Judgement calls made in this document are
in `docs/LOG.md`, entries 31 to 34.
