# Providers

Status: draft, 2026-10-31.

This document owns the provider interfaces: the rules every provider follows,
error classification, and each interface's methods. It merges
the first design's interfaces and contracts, with the
changes listed in section 2. Which steps call which provider is in `docs/04`;
how providers are selected and configured is in `docs/07`.

Signatures are C#, abbreviated: every method is async, takes a
`CancellationToken` (omitted below) and returns `ProviderResult<T>`.

---

## 1. Rules every provider follows

| Rule | Detail |
|---|---|
| Base interface | `Describe()` returns type, name and version. Each provider's factory lists the settings it accepts; any other key is refused when the providers are composed. `CheckAsync()` is called at startup and run start |
| Configured providers | A run checks, when it starts, that a provider of every type its plan needs is configured (P9, check 21), asking for the instance that serves each step: an agent step's runtime is the one its role maps to (`role_mapping`), a dry run's the `dry_run` instance. Providers declare no capabilities: each implements its whole interface, and a flag is added when a real provider lacks something |
| Short and bounded | No method waits on human or external time. Long work is started and polled; waiting is the engine's (`docs/02` section 2.3) |
| Classified results | Expected failures are `ProviderError` values with a class and a reason (section 1.1). Inside a provider they are thrown as a `ProviderException` and converted once, by the public method (`ProviderCall.RunAsync`, section 4); no provider throws one to its caller. Any other exception is a programming error or the caller's cancellation. The engine's decorator records one on the call's span and re-throws it, so the caller decides: an engine action stops for a person (an intervention), and only network faults are retried (LOG 303) |
| Every success mapped | Every documented success response of the remote system maps to a result, including empty ones such as GitHub's 204 for a merge with nothing to merge. An unmapped success is `unexpected_response`, a **work** error, so it is never retried forever (Spike 3) |
| Idempotent creates | A create method takes an idempotency key and writes a hidden marker into the object. On a retry the provider finds an object carrying the key's marker and adopts it rather than create another, because a timed-out create may already have happened. A tracker's search can miss a very recent ticket, so a rare duplicate ticket is accepted (section 3.6) |
| Credentials | From the credential broker (section 3.13) where one serves the system (GitHub), else from the secrets provider by a `*_ref` setting. No configuration holds a credential's value (F2) |
| Transport-neutral | Plain serialisable records only; no third-party SDK types. A remote provider adapter (gRPC or HTTP, for providers in other languages) stays possible; it is not built in version 1 |
| Observability | The engine's decorator adds spans, timeouts and classification; providers add attributes only |
| Contract tests | One suite per interface, except secrets and the credential broker, shipped with the engine. It includes every documented success response. A provider conforms only if it passes |

### 1.1 Error classification

| Reason | Class | Retry | Meaning |
|---|---|---|---|
| `unreachable`, `server_error`, `internal_error` | Infrastructure | Yes, with backoff | The remote or the network failed; the work did not happen |
| `timeout` | Infrastructure | Yes | The work **may** have happened: a create adopts the object carrying its marker |
| `rate_limited` | Infrastructure | Yes, honouring `retry_after` | — |
| `unauthenticated`, `forbidden` | Infrastructure | Once, by the provider, after about 2 s, with a freshly issued credential; then the engine stops for a person: an action, a `clean_up` or the agent step raises an intervention naming the configuration fault, and run start refuses the start (LOG 147). What the person is told to check comes from the provider that failed: the GitHub providers name the App's key, installation and permissions, Jira its secret, Slack its bot token; a provider that gives no hint gets a neutral one naming no system (L10, LOG 451) | Almost always configuration |
| `not_found`, `conflict`, `validation_failed`, `rejected` | Work | No | The remote answered; the step maps it to an outcome or an intervention. A permission the provider's identity lacks (GitHub's 403 "Resource not accessible by integration") is `rejected`, named a configuration fault: it does not heal, so it stops for a person at once (LOG 119) |
| `base_moved` | Work | No | A push was refused because the target moved since it was read |
| `capability_missing` | Work | No | — |
| `unexpected_response` | Work | No | An unmapped success |
| `partial` | Work | The step decides | Some of the work happened |

Infrastructure retries never use a step's attempts (`docs/01` section 4). A
step may reclassify a provider's error because it knows the intent (`docs/04`
section 1).

### 1.2 Default timeouts

The engine's decorator sets a timeout per call by provider type (LOG 304):

| Provider types | Timeout |
|---|---|
| Tracker, code host, notifications, findings source, secrets, credential broker, record store | 30 s |
| VCS, CI, artifact store | 5 min |
| Sandbox, agent runtime, validator | None: the provider's own limits (5 minutes for each Docker command) and the step's timeout bound them; heartbeats show only that the worker lives |

---

## 2. Changes from the first design

| Change | Why |
|---|---|
| The review provider is replaced by a **findings source** provider: an external reviewer that returns findings (an AI review on a pull request). The standard reviewer is an agent step (RW5) | One way to run an agent |
| New **validator** provider | The plug point for deterministic cross-artifact checks (RW7) |
| New **toolset** provider | External MCP servers for agents, proxied by the engine (from FF). Not in version 1 (section 5) |
| CI provider gains `HasCiAsync` | `ci.checks` must tell "no CI" from "not started" without GitHub-specific logic in the step (`docs/04` section 13). It replaced `GetExpectedRunsAsync`, which predicted the runs from workflow triggers (LOG 147) |
| Code host loses `CreateBranchAsync` | Work branches are created by a VCS push (`docs/04` section 7) |
| Tracker statuses are mapped from the library's status names in provider configuration (`status_map`); a status the map does not name is the tracker's status of the same name, and no provider knows a library's statuses (L8) | Templates name statuses abstractly (`docs/03` section 2.5), and a provider that knew std's names would be part of std |

---

## 3. The providers

| # | Provider | Used by |
|---|---|---|
| 3.1 | Sandbox | Agent steps, `test.run`, `test.integration`, `analysis.run` |
| 3.2 | Agent runtime | Agent steps |
| 3.3 | VCS | The engine's pushes, catch-up and merges |
| 3.4 | Code host | Pull requests, checks, protection, comments |
| 3.5 | CI | Tiers delegated to CI, `ci.checks` |
| 3.6 | Tracker | `tracker.update`, declarative tracker updates |
| 3.7 | Findings source | `findings.record` |
| 3.8 | Validator | `artifact.validate` |
| 3.9 | Toolset | Agent steps, through the engine MCP server |
| 3.10 | Notifications | Decisions and stuck runs |
| 3.12 | Artifact store, record store, secrets | The engine itself |
| 3.13 | Credential broker | Every provider |

Temporal and the worker platform are configuration only (`docs/07`).

The test doubles are in `FeatureFlow.Providers.Testing` (`TestingProviders.Factories`): the `memory` providers, the
`fake` provider of any type but the stores and secrets, which only describes itself, and the `scripted` and
`recording` agent runtimes. Each is development-only: composition refuses an instance of one unless the installation
sets `development: true` (L4). No `src/` project references the package, and the engine's hosts hold it only when
built with `-p:TestDoubles=true` (`--build-arg TEST_DOUBLES=true` for an image), so a production image does not contain
it. `deploy/k3d/up.sh` builds its images that way, for the smoke installation (`deploy/k3d/smoke`). An action
that no handler or configured provider can serve stops for a person (`docs/04` section 1).

The VCS, code host and CI interfaces as built in M5 differ from the signatures below: catch-up and merge take an
expected revision and a key, the code host reads a file and has no merge method, and CI results are returned as
unparsed files. LOG 107 lists them.
How the Git, GitHub and GitHub Actions providers meet them, and the engine's new `actions: write`, are LOG 108
to 115.

The tracker, findings source and validator interfaces as built in M6, the code host's comments, and the findings
ledger and artifact index in the record store differ from the signatures below: LOG 148 to 151. How the GitHub
Issues tracker maps statuses, parents and links is LOG 184; the Jira tracker, LOG 301. The engine's decorator
(spans, timeouts, classification) is LOG 303 and 304.

The notifications interface as built in M7, and the records M7 adds to the record store (overrides, notification
de-duplication, sessions and their checks), differ from the signatures below: LOG 201 and 202.

### 3.1 Sandbox

```csharp
record SandboxSpec(string Key, string Home, IReadOnlyDictionary<string, string> Environment,
                   IReadOnlyList<string> Folders, string? Image = null);

interface ISandboxProvider : IProvider {
    Task<..SandboxHandle> CreateAsync(SandboxSpec spec);
    Task<..SandboxHandle> AttachAsync(string key);
    Task<..CommandHandle> StartCommandAsync(SandboxHandle s, SandboxCommand command, string key);
    Task<..CommandHandle> AttachCommandAsync(SandboxHandle s, string key);
    Task<..CommandStatus> GetCommandStatusAsync(CommandHandle c, long cursor);
    Task<..Unit>          CancelCommandAsync(CommandHandle c);
    Task<..Unit>          CopyInAsync(SandboxHandle s, ArtifactRef source, string path, bool readOnly);
    Task<..ArtifactRef>   CopyOutAsync(SandboxHandle s, string path);
    Task<..Unit>          MakeReadOnlyAsync(SandboxHandle s, string path);
    Task<..Unit>          DisposeAsync(SandboxHandle s);
}
```

Signatures here and in sections 3.2, 3.3 and 3.13 are those built in M4 (LOG 103),
abbreviated: every method also takes a cancellation token, and `..X` stands for
`ProviderResult<X>`.

- `SandboxSpec` gives the step's key, the engine-controlled home (DR19),
  environment and folders. The checkout is the VCS provider's (`CheckOutAsync`,
  section 3.3), not the sandbox's.
- `SandboxSpec.Image` is the repository's `environment.image` (`docs/07`
  section 4), or null for the sandbox's own `image` (LOG 440). The agent step
  passes its work branch manifest's image; `test.run` and `analysis.run` pass the
  parent branch's, as they do its `setup`, because both shape the evidence. The
  sandbox never reads the manifest itself. A container sandbox uses the image
  only when it is its own or matches one of its `allowed_images`, and refuses any
  other as `cannot_answer`, which stops the step for a person (LOG 441).
- After a worker restart the agent worker re-attaches a step's sandbox by its
  key (`AttachAsync`); one that cannot be found, or whose preparation did not
  finish, is made again, as for a lost sandbox.
- Read-only checkouts are enforced by the sandbox (`MakeReadOnlyAsync`), not the
  agent.
- Commands are started and polled; `AttachCommandAsync` re-attaches to a running
  command after a worker restart (Spike 1).
  A read of a running command's output never ends inside a character: the cursor
  stops before one that is not yet fully written, and the next read returns it whole.
- Every sandbox has the engine's hook client and MCP endpoint configured, with
  the per-step token (`docs/02` section 4.2).
- Network policy, CPU and memory limits are applied by every built sandbox.
  Docker also limits processes. FF's containers had none (`../feature-factory/issues.md`).
- A sandbox always reaches the agent worker (its `urls` and model proxy), and
  never Temporal, the stores or anything else on its host or cluster. What else
  it reaches is the instance's `network_access` (`docs/07` section 2): the
  `internet`, an `allowlist` or `none`. Only the installation file sets it; the
  agent has neither that file nor the rights to change the rules. The run page
  shows the setting, and a step's events what its sandbox was created with.
  Docker closes the network with rules inside the container (LOG 291); the
  Kubernetes pod sandbox with network policies (LOG 294). Both share one command
  machinery (LOG 292) and pass `SandboxContract`, which checks the network.

**The base sandbox image.** The engine ships one base image, `src/Providers/FeatureFlow.Providers.Docker/sandbox.Dockerfile`
(Debian with Node, Python 3, Claude Code and Copilot CLI 1.0.107, pinned; LOG 497). An installation's sandbox `image` is it or an image built
on it. A repository that needs a toolchain (a .NET SDK, a JDK) names its own image in `environment.image`,
built `FROM` the installation's image, and the installation lists it in `allowed_images` (LOG 441). The
engine neither builds nor pushes images: Docker pulls an absent image at creation, a Kubernetes node as it
schedules the pod. What the engine requires of an image (LOG 443):

| Requirement | Why |
|---|---|
| Linux on glibc, with `sh`, coreutils, `tar`, `awk`, `getent`, `setsid` and `setpriv` (util-linux), and `git` | The shared command machinery (LOG 292), the self-contained sandbox client (LOG 67) and the Git provider's checkout run on them |
| The agent's user (the sandbox's `user` setting, default `node`, uid 1000), unprivileged; root reachable by the engine's exec | Commands run as the agent's user under `setpriv`; copies, read-only paths and the network rules are root's |
| `iptables` and `ip6tables` (Docker), `tini` (Kubernetes) | Docker closes the network from inside the container, and a sandbox without them is removed at creation; the pod runs `tini -- sleep infinity` |
| `claude` and `copilot` on `PATH`, at versions the runtimes support | Only for agent steps run by those runtimes; tests and analysis do not use them |
| `python3`, the distribution's, without pip or packages | The engine does not run it: agents script with it by habit, and lose a turn where it is missing |
| No `ENTRYPOINT` that does not run its arguments, and nothing at start that needs the network | Docker starts the container as `sleep infinity` with its own init; the network is closed before anything else runs |
| Nothing relied on in `/ff`, the home directory, `USER`, `WORKDIR` or `ENV HOME` | The engine creates `/ff` and the home per step (DR19), sets `HOME`, and runs each command as a named user in a named folder |

A repository image adds to the base with root (`RUN apt-get install …`) and removes nothing from it. At
run time its sandbox has the same network as any other (LOG 291, 294).

### 3.2 Agent runtime

```csharp
interface IAgentRuntimeProvider : IProvider {
    Task<..AgentSession>  StartAsync(SandboxHandle s, AgentTask task, AgentLimits limits);
    Task<..AgentSession>  AttachAsync(SandboxHandle s, AgentTask task);   // a running session, by the step's key
    Task<..AgentSession>  ContinueAsync(SandboxHandle s, AgentTask task, AgentLimits limits, string message);
    Task<..AgentProgress> GetProgressAsync(AgentSession session);   // finished, turns
    Task<..AgentResult>   GetResultAsync(AgentSession session);     // how it ended, transcript
    Task<..Unit>          StopAsync(AgentSession session);
}
```

- `AgentTask` carries the rendered task, the reporting preamble, tool allow-list,
  skills and resources paths, the MCP endpoint, model and limits.
- The `report` tool's record is the source of truth for the agent's report
  (`docs/04` section 3.3); `GetResultAsync` gives how the session ended and its
  transcript. A session-end hook only wakes the engine. There is no file report
  (L5, LOG 448).
- `ContinueAsync` continues an ended session with a message: a rejected
  report's errors, or word that the attempt was interrupted. It must work in a
  fresh worker process.
- Files opened are recorded from hooks. A workflow may require coverage of
  changed files; the engine only records it.
- Measured (Spike 2): Claude Code supports hooks on
  Windows and macOS but only the Anthropic API; Copilot CLI works through an
  OpenAI-compatible router but its tool-call hooks did not fire with a
  third-party model.
- Built in M8: the Copilot CLI runtime, reaching the model through the model
  proxy, with SP5's checks held live (LOG 293, 296). Each step's runtime
  instance and model follow its role (`role_mapping`, LOG 295). How the CLI
  reaches the proxy follows its instance's `model_access.auth` (LOG 496, 497):
  - `github`, Copilot quota: the CLI runs in its native GitHub mode.
    `COPILOT_API_URL` (read by the CLI, not documented) points its Copilot API
    at the proxy, and `COPILOT_GITHUB_TOKEN` holds `ghs_` and the step's token;
    there is no `COPILOT_OFFLINE` and no `COPILOT_PROVIDER_*`. The CLI makes its
    own requests, so GitHub's billing headers are its own. Its few calls to
    `api.github.com` carry only the step's token, which GitHub refuses, and do
    not stop the session; nor does its `GET /agents/tasks/<session id>`, which
    reaches the agent endpoint outside `/model/` and is answered 404 (both
    accepted, LOG 496). Models are named as in Copilot's catalogue
    (`claude-haiku-4.5`), and must offer `/v1/messages` or `/chat/completions`:
    `/responses` is not forwarded.
  - `api_key` or `oauth`: the proxy is a custom Anthropic provider, offline,
    with the step's token as its key (LOG 293).
- Copilot's home (`COPILOT_HOME`) belongs to one step: created at its first
  session, root's and sticky (1777) with the engine's settings read-only. A
  continuation keeps only what `--resume` reads (`session-state/`,
  `session-store.db*`, `config.json`), so nothing else the agent adds, such as
  a `settings.local.json` or a skill, reaches a later start-up; the home is
  removed when the step ends, so nothing outlives the step (M8 follow-up 15,
  LOG 497). The base image pins Copilot CLI 1.0.107, the version the native
  mode was shown on (spike 0); the Copilot Live tests re-check any bump
  (LOG 497, 498).
- **A runtime whose CLI runs in a sandbox** derives from
  `SandboxedAgentRuntime` (`Providers.Shared`, section 4; F12, A5), which holds the session lifecycle: a
  session is the CLI started by key in the step's sandbox from settings files
  the engine writes read-only, found again by that key, polled for its activity
  as its output grows, read
  when it ends (the engine-unreachable marker, an API error by its status, a
  lost process, the exit code) and stopped by cancelling it. A runtime supplies
  its command line, environment, settings files, transcript parser, transcript reader,
  the tools it offers for each tool class with the other names its hooks report
  for them (one table), how its CLI is told a call is denied, and how it is
  stopped when the engine is unreachable.
- **One reader for a runtime's output** (a `TranscriptReader`, LOG 544), in the
  runtime's own package: `CopilotReader` for Copilot CLI's JSON-lines session
  events, `ClaudeReader` for Claude Code's stream-json. It serves
  the API's readable transcript (whole text, as turns) and for live activity (fed
  as the output grows). Each poll, the runtime feeds the output written after its
  cursor; the reader keeps a partial last line for the next chunk and returns the
  activity entries the complete lines finished, capped (`docs/04` section 3.1),
  as `AgentProgress.Activity`. Turns and entries come from the same code for each
  event, so the two views cannot drift; streamed pieces make no entry.
  `AgentProgress.Turns` counts the agent's messages. Every attach, by a new
  worker or by the same one on a retried attempt, registers a fresh live reader
  at the start of the output, so the entries are numbered as before and two
  attempts never share a reader. The live reader keeps no turns and only the tail
  of a running shell's output; a session's reader is dropped when its result is
  collected or it is stopped. For a stored transcript, the runtime's factory
  gives the API its reader (`ProviderFactory.ReadTranscript`). The API asks each
  runtime in the host in turn, configured or not, and the first that knows the
  text reads it; Copilot CLI's knows any text with a dotted event type
  (`user.message`).
- **Hooks are read by the runtime** (`IAgentHooks`, LOG 444). Every runtime's
  settings call the same hook command, `ff-sandbox hook <event>`. The step's
  token names its runtime instance; the agent worker asks that instance to read
  the hook input as a tool call (its class: `read`, `search`, `edit`, `shell`,
  or `engine` for the engine's MCP tools; the file; the command), and the hook
  policy decides on classes alone. A denial carries the runtime's reply: Claude
  Code exits 2 with the reason on standard error; Copilot CLI, which shows the
  agent only the exit code of a hook that exits 2, prints its JSON decision with
  the reason and exits 0. A tool the runtime does not map is denied; a call with
  no decision (a revoked token) is blocked with exit 2. When no replica answers
  for the hold (R19), the hook command marks the session stopped and, on the
  pre-tool-use hook, applies the reply the runtime gave it in its environment
  (`FF_HOOK_UNREACHABLE`): Claude Code's `continue: false`, which stops the
  session, or exit 2 for Copilot CLI, which blocks the call. With no reply it
  blocks the call with exit 2, so the hook fails closed for any runtime.
- **The agent runtime contract** (`AgentRuntimeContract`, LOG 447) drives a
  runtime against a scripted sandbox and a stand-in for its CLI, with no model,
  credential or container. The stand-in reads the settings and command line the
  runtime wrote as the CLI does, prints the CLI's output, and sends its hook
  input. The suite checks: settings written read-only, calling the sandbox
  client for every hook, with DR16's timeouts; the step's token and no
  credential in the environment, and the task only in the prompt file; only the
  role's tool classes offered; every tool name the CLI's hooks can report, offered
  or not, read as the class of the CLI's tool, one tool at a time, by the
  stand-in's own table; a denial the CLI blocks with the reason shown; the
  engine-unreachable reply, which the CLI blocks; and the lifecycle (start,
  turns, result, continuation of the same session, re-attach by a new worker,
  stop, and each way a session ends). Claude Code and Copilot CLI pass it; any
  tool moved to the wrong class or left unmapped fails it (LOG 447). Integration
  tests run the real CLIs against a scripted model.

### 3.3 VCS

```csharp
interface IVcsProvider : IProvider {
    // A working copy in a sandbox, reached through the sandbox provider
    Task<..Unit>         CheckOutAsync(RepoRef repo, string sourceReference, string revision,
                                       string branch, WorkingCopyRef target);   // a bundle, no remote
    Task<..string>       GetRevisionAsync(WorkingCopyRef copy);
    Task<..bool>         IsDirtyAsync(WorkingCopyRef copy);
    Task<..string?>      CommitAllAsync(WorkingCopyRef copy, string message);
    Task<..CommitBundle> FetchCommitsAsync(WorkingCopyRef copy, string sinceRevision);
    Task<..int>          CountCommitsAsync(WorkingCopyRef copy, string fromRevision, string toRevision);
    Task<..IReadOnlyList<string>> ChangedFilesAsync(WorkingCopyRef copy, string fromRevision, string toRevision);
    Task<..IReadOnlyList<string>> FilesAtAsync(WorkingCopyRef copy, string revision, IReadOnlyList<string> paths);   // those that are files there
    // The remote, through the engine's own clones (docs/02 section 6)
    Task<..string?>      ResolveAsync(RepoRef repo, string reference);   // null when absent
    Task<..bool>         DescendsFromAsync(RepoRef repo, string revision, string ancestor);
    Task<..string?>      MergeBaseAsync(RepoRef repo, string a, string b);
    Task<..PushResult>   PushAsync(RepoRef repo, string reference, string revision,
                                   CommitBundle? commits, string? expectedOldRevision);
    // M5
    Task<..CatchUpResult> CatchUpAsync(RepoRef repo, string parent, string work,
                                       string expectedWorkRevision, string message);
    Task<..MergeResult>  MergeAsync(RepoRef repo, string testedRevision, string target,
                                    string expectedTargetRevision, bool squash, string message);
}
```

- Version 1 implements Git only; the interface speaks of revisions and
  references, not Git types.
- `PushAsync` and `MergeAsync` refuse with `base_moved` if the target is not
  the expected revision. That refusal is what makes the lock-free merge safe.
- Agents never call this provider.

### 3.4 Code host

```csharp
interface ICodeHostProvider : IProvider {
    Task<..string>           GetDefaultBranchAsync(RepoRef repo);
    Task<..BranchProtection> GetBranchProtectionAsync(RepoRef repo, string branch);
    Task<..RepoFile?>        ReadFileAsync(RepoRef repo, string path, string reference);
    Task<..PullRequestRef>   OpenPullRequestAsync(RepoRef repo, PullRequestSpec spec, string key);
    Task<..PullRequestRef>   UpdatePullRequestAsync(PullRequestRef pr, PullRequestSpec spec);
    Task<..PullRequestState> GetPullRequestAsync(PullRequestRef pr);   // state, head, approvals, merged by whom, size
    Task<..IReadOnlyList<PullRequestFile>> ListPullRequestFilesAsync(PullRequestRef pr);   // path, status, +/-
    Task<..Unit>             ClosePullRequestAsync(PullRequestRef pr, string? comment);
    Task<..PullRequestRef>   CreateRevertPullRequestAsync(PullRequestRef pr, string key);
    Task<..CheckStatus>      GetCheckStatusAsync(RepoRef repo, string revision);
    Task<..CommentRef>       AddCommentAsync(PullRequestRef pr, string body, string key);
}
```

- The default branch is always read from here, never from configuration or the
  plan (F1, F10).
- `GetBranchProtectionAsync` only checks protection exists; the engine's
  identity has no permission to change it (F5).
- `GetPullRequestAsync` reports who merged, so `scm.merge` can detect a person's
  merge on the code host, and the pull request's size (additions, deletions,
  changed files) and mergeable state where the host gives them.
  `ListPullRequestFilesAsync` lists its files; GitHub gives the first 300
  (`GET /pulls/{n}/files`, three pages). The engine records both on each read
  of a run's pull request (`docs/04` section 7.2, LOG 531).

### 3.5 CI

```csharp
interface ICiProvider : IProvider {
    Task<..CiRunRef>    TriggerAsync(RepoRef repo, CiJobRef job, string commit);
    Task<..CiRunStatus> GetRunStatusAsync(CiRunRef run);
    Task<..CiRunResult> ReadResultsAsync(CiRunRef run);    // parsed test results where available
    Task<..ArtifactRef> ReadLogAsync(RepoRef repo, CheckRun check);   // the log of the job behind a check
    Task<..bool>        HasCiAsync(RepoRef repo, string head);   // any CI configured at this head
}
```

- Tiers that need Docker or Windows run in CI by default, so this provider is on
  the main path. Spike 2 dispatched such a tier and polled it to green.
- A trigger is not idempotent. The dispatch returns the run's id, which the
  engine records as the step's own event, so the activity's retries poll that
  run. A trigger retried after a lost answer dispatches again; the rare
  duplicate run is accepted (LOG 147).
- The record's time is the run's dispatch time (`CiRunRef.DispatchedAt`).
  GitHub's run lookup can answer 404 for a few seconds after the dispatch
  returned the id, so the GitHub Actions provider reports a run it reads 404
  for as `queued` until `DispatchGrace` (5 minutes) after its dispatch, and
  only then as `not_found`, a work failure. The step keeps polling meanwhile, as
  for any queued run; a run with no dispatch time gets no grace (LOG 500).
- `ReadLogAsync` gives `ci.checks` a failed check's log as plain text. GitHub
  Actions finds the job from the check's link; a check of any other app is
  `not_found` (LOG 593).
- `HasCiAsync` answers only "is CI configured for this head" (for GitHub
  Actions, a workflow file exists), so `ci.checks` knows to wait a while for a
  first check. Which runs must pass comes from the target branch's required
  checks, not from evaluating workflow triggers (LOG 147).

**The CI workflow contract (GitHub Actions; LOG 112, 119).** The provider dispatches a tier's job (its workflow file, from
the manifest's `ci.job`) on the repository's **default branch**, so the workflow definition and what it does with the
repository's secrets are reviewed code, never a file the agent edited. A workflow used as a CI job must:

- be triggered by `workflow_dispatch` and declare an input `commit_sha`; the provider sets it to the revision under
  test, and GitHub refuses to dispatch a workflow that does not declare it;
- check that revision out (`actions/checkout` with `ref: ${{ inputs.commit_sha }}`) and build and test only it,
  because the run's own `head_sha` is the default branch's and its results are filed under `commit_sha`;
- upload its result files (`.trx`, JUnit `.xml`, `.sarif`) as artifacts under 100 MB, the provider's one cap on
  downloads (logs and each decompressed result file included; LOG 147);
- set `permissions: contents: read`, so the code under test cannot write to the repository through `GITHUB_TOKEN`;
- if it is also triggered by `push` on the branches agents write to (`ff/**`), use no secrets. A push runs the
  workflow file as the pushed commit has it, which the agent may have edited, so any secret that run can reach is
  exposed to the agent's code. Keep secrets for jobs that run only from the default branch (LOG 119).

### 3.6 Tracker

```csharp
interface ITrackerProvider : IProvider {
    IReadOnlySet<string>?        MappedStatuses { get; }   // the statuses status_map names; null: no map to configure
    Task<..Issue>                GetIssueAsync(string key);
    Task<..IssueRef>             CreateAsync(IssueSpec spec, string key);
    Task<..IssueRef>             UpdateAsync(IssueRef issue, IssueSpec spec);
    Task<..Unit>                 TransitionAsync(IssueRef issue, string status);   // a library status name
    Task<..Unit>                 LinkAsync(IssueRef from, IssueRef to, string linkType);
    Task<..Unit>                 CommentAsync(IssueRef issue, string body);
}
```

- Field and status mapping are provider configuration: the instance's `status_map` maps a library status such as
  `code_review` to the tracker's own status name (`docs/07` section 2). A status the map does not name is the tracker
  status of the same name: a Jira status so named, a GitHub label so named. No provider has a built-in map, so an
  installation states one for each status its library uses; std's are in `docs/07` section 2.
- A run whose plan moves issues to statuses of which the tracker's `status_map` names none is refused at run start,
  beside check 21, naming the instance and `status_map` (`docs/09` section 2). A map naming at least one is accepted.
  A run already started is not checked again, so at start-up the host logs a warning, once, for each tracker instance
  that has statuses to map (`MappedStatuses` not null) and no `status_map`: its statuses pass as their own names.
- GitHub Issues has no statuses of its own. A transition leaves one mapped label (or closes the issue, for `closed`);
  a label an unmapped status added is not a mapped one, so a later transition leaves it, and a read reports a mapped
  status only. Map every status a run uses.
- Transitioning to the current status succeeds.
- **A retried create can, rarely, make a duplicate ticket.** A create searches once for its marker, then creates. The
  search misses the first ticket if the retry comes before the tracker's search shows it (GitHub's lists and Jira's index
  lag a create by seconds) or, on GitHub, if more than a hundred issues and pull requests were opened since, because the
  search reads the newest hundred. This needs a create that succeeded but whose answer was lost, such as a timeout. The
  run goes on with the second ticket; close the other one by hand.

### 3.7 Findings source

```csharp
interface IFindingsSourceProvider : IProvider {
    Task<..CollectHandle>  RequestAsync(FindingsTarget target, string key);   // e.g. ask for a review of a head
    Task<..CollectStatus>  GetStatusAsync(CollectHandle handle);              // pending, ready, unavailable
    Task<..ArtifactRef>    ReadFindingsAsync(CollectHandle handle);           // a findings report artifact
}
```

- Version 1 has one: Copilot review on a pull request (composed with the code
  host provider).
- The result is a findings report in the same type an agent reviewer produces,
  so `findings.record` treats both alike.
- A source that cannot review (not enabled, ignored the request) reports
  `unavailable`, which `findings.record` returns as an outcome, so a repository
  without it does not stop a run (from FF).

### 3.8 Validator

```csharp
interface IValidatorProvider : IProvider {
    IReadOnlyList<ValidatorDescriptor> Validators();   // name, subject types, options schema, offered reports
    Task<..ValidationResult> ValidateAsync(string validator, IReadOnlyList<ArtifactRef> subjects,
                                           IReadOnlyDictionary<string, object> options,
                                           FrozenRepositories repos);
}
```

- Deterministic: the same subjects, options and frozen commits give the same
  result. Validators read artifacts and evidence; they do not call other
  systems.
- A result lists findings with codes and severities, the verdict, and any report
  offered (a verification report, a trace report), which become evidence.
- The engine ships one validator provider with the standard set (`docs/04`
  section 10.2). An organisation adds its own as another provider.

### 3.9 Toolset

An external MCP server whose tools an agent role may use, for example Jira,
Confluence or an observability system.

```csharp
interface IToolsetProvider : IProvider {
    Task<..IReadOnlyList<ToolDescriptor>> ListToolsAsync();
    Task<..ToolResult> CallAsync(string tool, JsonDocument arguments, ToolCallContext context);
}
```

- The engine MCP server **proxies** these tools to the agent. The external
  server's credentials stay with the engine, never in the sandbox (from FF's
  design for external MCP servers).
- A role names toolsets and, optionally, a tool allow-list within each. Version 1
  connects no external toolsets: the engine refuses at load a `toolset`
  provider type, a role's `toolsets` and a library item's
  `requires.toolsets`, each naming its key (LOG 339). This section describes the design for when
  toolsets are built (section 5).
- Each call is recorded on the timeline with the step and the tool. A tool that
  writes (creating a ticket) is marked as writing in its descriptor, so a role
  with `write_access: none` cannot call it unless the role allows it explicitly.

### 3.10 Notifications

```csharp
interface INotificationsProvider : IProvider {
    Task<..MessageRef> SendAsync(string channel, Notification message, MessageRef? thread);
    Task<..MessageRef> PostDecisionAsync(string channel, DecisionRequest request, MessageRef? thread);
}
```

- Slack first; no chat-specific types outside its provider.
- Events, by name: `decision_needed` (with its kind), `reminder`, `resumed`,
  `completed`, `failed`, `stalled`, `stuck`. Configuration routes and filters by
  these names. One thread per root run; children reply in it (from FF).
- `reminder` is the decision request again for a wait still open after each
  `notifications.reminder_interval` (`docs/04` section 4), with
  `DecisionRequest.Reminder` its number (0 for the first request); Slack titles
  it "Reminder <n>". Sent once per wait and number.
- `PostDecisionAsync` does not wait for the answer. A chat answer reaches the
  inbound gateway and becomes an API decision call.
- De-duplicated per run, step, attempt and event, so a restart does not repeat a
  message.
- Sent beside the run, so a slow or broken chat service never delays it. What a
  run records is handed to a small workflow of its root run (`Notify`, id
  `notify:<root run>`), which sends one message at a time, each in its own
  activity. Temporal retries a failed send for ten minutes; one the chat refuses
  (an unknown channel) is not retried. A message that finally fails is dropped
  with a warning in the orchestration worker's log, and the next is sent.

### 3.11 Interactive sessions: no provider

There is no provider for where a person works in a session (`docs/04` section
4.4). The engine always hands off to the person's own agent tool on their
machine (RW18), with instructions for `ff session` and its MCP server (`ff
session mcp`). Submission and checks go through the API. An installation that
still names `providers.session_surface` is refused at load, with a message to
remove it.

### 3.12 Artifact store, record store, secrets

```csharp
interface IArtifactStoreProvider : IProvider {
    Task<..ArtifactRef> PutAsync(Stream content);
    Task<..Stream>      GetAsync(ArtifactRef reference);
}

interface IRecordStoreProvider : IProvider {
    Task<..Unit>           AppendAsync(RecordBatch records);   // runs, steps, decisions, overrides, findings, evidence, cost, timeline
    Task<..QueryResult<T>> QueryAsync<T>(string queryName, IReadOnlyDictionary<string, object> parameters);
}

interface ISecretsProvider : IProvider {
    Task<..SecretValue> ResolveAsync(SecretReference reference);
}
```

- The artifact store is immutable and content-addressed. Named pointers (the
  latest revision of a logical artifact) are records, not blobs.
- A record's text (`Detail`, `Result`, `Prompt`) is for people. What code needs
  from it is in a field of its own: a timeline entry's execution, outcome, wait,
  actor, reminder number and why there was nothing to do; an answer's or override's `State`
  (`DeliveryStates`: `sent`, `pending`, `delivered`, `refused`); an agent
  event's `Data`. So rewording a text changes nothing. A record written before
  a field existed has none: its text is shown and never read for the value.
- The record store takes named queries, not SQL, so a provider cannot leak its
  storage engine into the interface. The query catalogue is in the engine
  (`Queries`, `FeatureFlow.Providers.Abstractions/Stores.cs`).
- Every record kind is declared once (`RecordKinds`,
  `FeatureFlow.Providers.Abstractions/RecordKinds.cs`; F17): its `RecordBatch`
  list, table (and `kind` value in a shared table), key and other columns,
  write rule and the change it makes. Every named query but `active_trees`,
  `finished_trees`, `open_waits`, `ledger`, `changes` and `latest_change` is declared over its kind (`RecordQueries`): its
  forms by the parameters given, filters, order and limit. There is
  one SQL record store (`SqlRecordStore`, `Providers.Shared`): one writer, one
  query builder that read the declarations, the six store-native queries and
  one list of schema scripts (`SqlRecordSchema`). SQLite and Postgres each add
  their dialect (`SqlDialect`: column types, JSON functions, the closing wait's
  body patch, `COLLATE "C"`, Postgres's NUL escape and changes lock), how they
  open, and which of their errors are expected. A new kind is one batch list, one
  declaration and, for a new table, one schema script, with no code in either
  store. Text orders ordinally in every store. Postgres applies each script once,
  by number; SQLite runs them all when it opens, so a script only creates what is
  missing. Existing databases open unchanged. There is no in-memory record store; tests use
  SQLite on a temporary file.

  | Write rule | Kinds |
  |---|---|
  | Replace if not older (`updated_at`) | runs |
  | Replace | locks, agent steps, sessions, session checks, findings, step states, pull requests, repositories |
  | Keep first | timeline, artifacts, notifications, finding events, activity |
  | Append | answers, reports, agent events, overrides |
  | A closing record keeps the opening one's body, set closed | waits |
  | An opening record is kept once; an answer or timeout replaces | questions |

- The record store numbers the changes each batch makes, in a `changes` table
  written inside `AppendAsync`'s own transaction, so no writer changes and none
  is missed (LOG 397): one `run_changed` per run whose records of a kind
  declared to change it (runs, timeline, answers, overrides, artifacts,
  sessions, findings, finding events, step states, pull requests) the batch
  writes, one `wait_opened` or `wait_closed` per wait record, and one
  `step_changed` per run and step whose activity, finding events or agent
  events it writes, an agent event's run and step read from its key
  `<run>/<step>/<n>` (`ChangeKinds.Of`, computed from the declarations, whose
  `ChangeEffect` is a set of flags and `StepOf` names the step; LOG 527, 577).
  `Queries.Changes` returns those after a sequence (`after`, ascending, at most
  500) and `Queries.LatestChange` the latest; `GET /events` reads them
  (`docs/02` section 7). The numbers are in commit order, so a reader that keeps
  its place misses nothing: SQLite has one writer; Postgres takes a
  transaction-scoped advisory lock before writing the changes, held to the
  commit, since identity order alone is not commit order. Rows are not pruned.
- `ledger` answers a run's findings ledger, its descendants' included, with
  every event of it, in one statement, so both are of one moment. The API's
  reads of findings take their histories from it. The findings
  actions take a finding's history, the counts and the ledger's version (the
  number of events) from it, so their queries do not grow with the findings.
- `active_trees` and `finished_trees` answer whole run trees, for `GET /runs`
  (`docs/02` section 7): those whose root is `starting` or `running`, and a page
  (`limit`, `offset`) of the others by when their root was last updated. The
  records the list shows of its runs (`waits`, `timeline`, `answers`, `lock`,
  `artifacts`, `pull_requests`) are read for all of them in one query each, by
  `run_ids`, a JSON array, in place of `run_id`.
- `open_waits` answers across runs: every open wait of a `starting` or
  `running` run, with its run, oldest first, at most 500, for `GET /attention`
  (`docs/02` section 7). It joins waits to runs on the run's status, so a run
  that ended without closing its waits (a terminated workflow, set by
  `  reconcile`) shows none. SQLite and Postgres index the open waits by
  organisation (`waits_open`, a partial index on `open`; schema script
  2). The two stores have the same indexes, from the same scripts. An existing SQLite database gains a
  missing one when the store opens it, which also refreshes the statistics SQLite
  needs to choose them (`PRAGMA optimize`). A wait that
  opened and closed between two records is never written (LOG 374), so it never
  appears. Known limit: the 500 are the organisation's oldest open waits, taken
  before `GET /attention` filters them by caller, so with more than 500 open a
  caller's newer waits drop out of its list; paging by the caller's scope is
  not in version 1.
- For the console (LOG 527): `step_states` answers a run's step counters
  (executions, attempts used, allowed with grants, granted), the last written
  per step; `pull_requests` a run's pull request records, the last written per
  repository and number; `repositories` the registered repositories by name;
  `recent_answers` an actor's answers, newest first, to a limit. Each is its own
  table in SQLite and Postgres (schema script 4), body as JSON, upserted. A wait record carries
  an intervention's `cause` and a patch approval's `patch`; a run record its
  level, parent step, tracker issue with title and link, and start (LOG 528).
  Older records lack them, and nothing is back-filled.
- `overrides_by_key` answers every run's overrides with one key, in the order
  appended. The API reads the roles granted on runs (`docs/05` section 3.4) with
  it on every request, so it has an index in SQLite and Postgres (schema script 6).
- Secret values are scrubbed at the logging layer.

### 3.13 Credential broker

```csharp
record CredentialScope(IReadOnlyList<string> Repositories, IReadOnlyDictionary<string, string> Permissions);

interface ICredentialBroker : IProvider {
    Task<..Credential> IssueAsync(Actor actor, string targetSystem, CredentialScope scope, TimeSpan ttl);
}
```

| Actor | Gets |
|---|---|
| The engine | Push and merge on the code host; GitHub Issues writes; CI triggers. Never permission to change branch protection |
| An agent step | No code host credential (LOG 95): its checkout arrives as a Git bundle with no remote. An agent that must read another repository will need a read-only credential, scoped to it and the run's repositories, for the step's lifetime (F5); not in version 1. No tracker identity |
| A model proxy | The model key. Never the agent (F6). Each agent runtime instance has its own, from its `model_access`, and a step's token selects its instance's (LOG 446). It forwards, by its `auth`, only `POST v1/messages` and `v1/messages/count_tokens` (`api_key`, `oauth`), or `GET meta`, `GET models`, `POST v1/messages`, `POST v1/messages/count_tokens` and `POST chat/completions` with the key as `Authorization: Bearer` (`github`, the account's Copilot API, whose models must offer one of those; `POST responses` is not forwarded; LOG 496), to its upstream's own scheme, host and port, and refuses anything else before reading the key (LOG 104). A `github` key is a fine-grained personal access token with only the Copilot Requests permission |

The broker refuses a request wider than it may grant; it never silently narrows
one. Spike 2 issued a 60-minute, one-repository token and refused wider
requests.

---

## 4. Packaging

A provider is added without a fork: the engine is built as packages, and an organisation's own host composes the
standard providers with its own.

| Rule | Detail |
|---|---|
| Version 1 | Providers are in-process .NET packages, one per provider project, plus `FeatureFlow.Providers.Standard`, whose `StandardProviders.Factories` is every standard provider's factories in one list. A host composes factory lists; configuration selects instances by type and kind (section 1). The engine's three hosts compose `StandardProviders.Factories`, and a development build of them the test doubles' `TestingProviders.Factories` too (section 3) |
| Interfaces and base classes | `Providers.Abstractions` holds only the interfaces, their records and constants, and the few helpers over them that the engine and the agent worker share (`RepositoryExtensions`, `ProviderError.ForStep`): no vendor's name and no provider's code, so a provider is added without editing it. The base classes providers may share are in `Providers.Shared`: `SandboxedAgentRuntime` and `TranscriptReader` for an agent runtime, `ShellSandbox` for a container sandbox, `SqlRecordStore` for a record store in a SQL database (section 3.12); so is what they share for passing errors on: `ProviderCall` (throw inside, convert once, one retry with a fresh credential) and `ProviderHttp` (connection failures, timeouts and error statuses as section 1.1's reasons). A provider that needs none references `Providers.Abstractions` alone; the engine never references `Providers.Shared`. The architecture tests check all of this (`AbstractionsRuleTests`, `ReferenceRules`) |
| Packages | Every library under `src/` is a package: the core, `Providers.Abstractions`, `Providers.Shared`, `Providers.Contracts` (an organisation's provider contract tests), the engine, the API, `Hosting`, `Testing.Workflows` and each provider. Not packed: the hosts, `ff` and `ff-sandbox`. One version for all (0.1.0; `-p:Version=` overrides). Packed to a folder only, never published to a feed: `dotnet pack FeatureFlow.slnx -c Release -o <folder>`; without Node, add `-p:ConsoleBuild=false`, which leaves the console out of the `FeatureFlow.Api` package, so a real distribution packs with Node |
| Organisation customisation | A **distribution repository**, not a fork: the organisation's own providers, a small host project that composes `StandardProviders.Factories` with its own factories (and `TestingProviders.Factories` if it serves development installations) and builds its worker and API images, and its configuration. `samples/distribution` is a working example: Acme's own validator (`acme_line_limit`), an agent runtime for an imagined CLI (built and listed, never run), Acme's host, and a workflow test that runs a library step using that validator, built from the packages alone (`docs/09` section 4.2). A fork is needed only for core changes, and is acceptable for bespoke authentication handlers (`docs/00` P13) |
| Not packaged yet | std, the library: a distribution names it as a `directory` or `git` library source (`docs/08` section 3). The sandbox client a distribution's agent image needs (`ff-sandbox`): with the published images (`docs/12` R4) |
| Later | A remote provider adapter for providers in other languages or needing isolation |

---

## 5. Not in version 1

| Item | Why |
|---|---|
| Windows sandbox provider | `docs/02` section 4.4 |
| Deployment provider | Delivery in version 1 is merging and reporting (RW15) |
| Feature-flag provider | Workflow concern; add when a workflow needs it |
| Interactive sessions other than hand-off (section 3.11) | Review rounds on a pull request, console chat, chat-thread questions: later, and a provider type only when there is a second way to choose |
| VCS systems other than Git | The interface allows one |
| Remote provider adapter | Section 4 |
| Toolset providers (section 3.9) | Product owner, 2026-11-21: not in version 1. Their settings are refused at load rather than accepted and ignored (LOG 339) |

---

## 6. Open questions

None that block the next documents. Judgement calls made in this document are
in `docs/LOG.md`, entries 35 to 37.
