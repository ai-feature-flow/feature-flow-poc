# Library

Status: draft, 2026-10-31.

This document owns workflow content: what a library holds, how it is found,
pinned and overridden, and what the standard library provides. The language
the content is written in is `docs/03`; the mechanisms it composes are
`docs/04`.

The library is where policy lives (P1). Everything the guardrail test (P2)
keeps out of the engine is a default here, which an organisation or a workflow
author may change.

---

## 1. Content types

| Type | Folder | What it is |
|---|---|---|
| Templates | `templates/` | Workflow definitions (`docs/03`) |
| Fragments | `fragments/` | Reusable step groups (`docs/03` section 11) |
| Tasks | `tasks/` | Markdown instructions for one agent step: objective, procedure, what each outcome means |
| Skills | `skills/` | Reusable guidance an agent reads on demand: one folder per skill with a `SKILL.md` |
| Roles | `roles/` | Agent roles: write access and tools (`docs/01` section 2.2). Toolsets and requirements are not in version 1: a role's `toolsets` and `requires` are refused at load, naming the key (LOG 339, 487) |
| Artifact types | `artifact_types/` | Schema (JSON Schema for data; required headings, front matter and identifier patterns for Markdown), the validators to run on production, `evidence: true` for engine-only types, `compatible_with` |
| Decision types | `decision_types/` | Names and default approval rules (`docs/05` section 4) |
| Prompts | `prompts/` | Markdown for decisions, pull request bodies, the agent reporting preamble |
| Status map | `status_map.yaml` | Abstract tracker statuses templates use (`in_progress`, `code_review`, `done`), which tracker provider configuration maps to real ones |

Validators themselves are code, supplied by validator providers (`docs/06`
section 3.8). Library content names them and sets their options.

### 1.1 References

One format everywhere:

```
<library>:<type>/<name>
```

For example `std:roles/implementer`, `acme:tasks/implement_ticket`.
`std` is the standard library. A reference names a content item, never a file
path; the manifest maps names to paths, so a library can reorganise its files
without breaking a plan.

In version 1 each library is loaded at the one version its source gives. A
dependency's `version` is refused at load (section 2), and so is a version
constraint in a reference (`acme@>=2.0.0:tasks/implement_ticket`), naming the
constraint as not supported in version 1 (LOG 487).

---

## 2. The manifest

`library.yaml` at the library root, from FF's manifest.

```yaml
name: acme_delivery
version: 1.4.0
description: Acme's delivery process

requires:
  engine: ">=1.0.0"
  plan_schema: 1
  capabilities: [code_host]     # provider types an installation must have configured

dependencies:
  - { name: std }

entrypoints:                  # templates a person starts from, listed first in the console
  - { template: ticket_delivery, when: "One ticket" }
  - { template: project_delivery, when: "A project spanning several epics" }
```

| Key | Effect |
|---|---|
| `requires` | Checked when a root run is created. An unmet requirement refuses the run and names what is missing |
| `dependencies` | Other libraries this one references, by `name` |
| `entrypoints` | Templates people start; others (child templates) are not offered. Each is listed through the API (`GET /templates`, `docs/02` section 7) with its `when` and its template's declared parameters and defaults |

`inputs`, `resources`, `notifications` and a dependency's `version` are not in
version 1 and are refused at load, each refusal naming its key (LOG 487), as
`requires.toolsets` is (LOG 339).

An unknown key or a malformed manifest makes the library invalid: new runs
using it are refused with the reason; runs already started are unaffected.

---

## 3. Sources

**Changed from the first design (review finding 5.4).** A library is a folder.
Where the folder comes from is a **source**:

| Source | Use |
|---|---|
| `directory` | A path the API service can read. The solo profile's normal source: edit a file, start a run, and the change is used |
| `git` | A repository, a reference (branch or tag) and optionally the library's folder in it, fetched by the API service at each read with its own Git credentials (LOG 286, 321). The usual source for a team or organisation |
| `package` | A NuGet package, for distributing versioned libraries publicly. Not in version 1 (LOG 287) |

Whatever the source, at run start the API resolves every content item the run
needs, stores each in the artifact store by content hash, and writes the run's
**lock** (section 5). Workers resolve content only by hash from the lock, so a
library edit never changes a run already under way, and no worker needs access
to the source.

---

## 4. Layers

| Layer | May |
|---|---|
| Base: `std` | Define everything |
| Organisation: libraries named in organisation configuration | Add content: its own templates, tasks and roles under its own name. Overriding a base item by name is not in version 1 (LOG 268); a library changes one std task or role by wrapping std's templates (section 4.1) |
| Repository: `feature-flow.yaml` | Nothing in version 1: a `library` section is refused, naming the key, by the step that reads the manifest (`docs/07` section 4, LOG 487) |
| Run: a library override | Replace content for this run's future steps (section 5.2) |

A template refers to content by library name, so an organisation that wants its own
`implement_ticket` writes `acme_delivery:tasks/implement_ticket` and a template that uses it.

### 4.1 Changing one std task or role

Std's templates are wrappers of fragments (`docs/03` section 11.1) whose roles, tasks and child templates are
reference parameters with std's defaults (section 6.3). An organisation changes one of them in every std
template by writing its item and a wrapper per template that binds it, without copying the templates:

```yaml
# acme_delivery:templates/epic_delivery
api_version: feature-flow/v1
kind: template
metadata:
  name: epic_delivery
  level: epic
  multi_repository_template: acme_delivery:templates/project_delivery   # an epic delivers one repository (docs/03 section 1)
parameters:
  epic_name: { type: string, required: true }
  engine_can_merge: { type: boolean, default: false }
  epic_angles: { type: array, default: [correctness, design, tests, security, specification] }
  ticket_angles: { type: array }                            # passed down to its tickets; not given, their template's default
use: std:fragments/epic_flow
with:
  reviewer_task: acme_delivery:tasks/review_change
  child_template: acme_delivery:templates/ticket_delivery   # so its tickets use acme's reviewer too
routes:
  merged: { end: completed }
  declined: { end: rejected }
```

The wrapper's steps keep std's ids, so std's workflow tests, the readable form and overrides naming a step
read the same. A change std does not parameterise, such as a route or a guard, still means a template or
fragment of the organisation's own.

---

## 5. The lock and mid-run override

### 5.1 The lock

At run start the engine pins every library and content item the run uses to an
exact version and content hash, and records the lock with the run. A child run
uses its root's lock. The lock is what lets an audit say exactly what an agent
read (P7).

### 5.2 Mid-run override

A **library override** replaces the content that future steps of a running run
resolve, for example a corrected task prompt. It does not change the plan.

| Rule | Detail |
|---|---|
| Who | A person with the role for content overrides (`docs/05` section 5). An agent may propose one, which becomes a decision |
| Scope | Steps that start after the override; steps in flight keep what they resolved. It applies to the run tree from that run down |
| Record | Actor, reason, old and new hash, and the step it applies from. A lock entry, not a plan revision |
| What it replaces | Tasks, prompts, skills and artifact types: not templates or fragments (the plan, changed by a patch), roles (`change_role`) or evidence types (F7) (LOG 212) |
| Protected steps | Allowed, with the `admin` role (`docs/05` section 5): correcting a broken prompt on a protected step is the main case. The record shows that a protected step is affected |
| Any run | Works on every run, whatever its template. FF could override only runs whose template spawned children (`../feature-factory/issues.md`) |

---

## 6. The standard library

`std` ships with the engine. Its templates reproduce the process FF proved,
with the first design's review and merge improvements. Everything here is
policy and may be replaced. The files are in `library/std/`; formats the design
left open are LOG 62 to 65, approved 2026-11-01.

### 6.1 Roles

| Role | Write access | Notes |
|---|---|---|
| `planner` | none | Std's planner and designer steps have `planning: { targets: [self], review: required }`, so a person's re-plan at them is accepted (LOG 509), and they may propose patches to their own run, each approved by a person (`docs/04` section 6.1). Large changes stay a planner's revision of its artifacts. A tracker toolset is not in version 1 (`docs/06` section 3.9) |
| `designer` | none | — |
| `implementer` | branch | `ask_human` enabled by its standard steps. `ticket_delivery`'s `implement` has `planning: { targets: [self], review: required }`: it may propose a step the plan did not foresee, a person approves each, and `verify` and `deliver` are protected (LOG 524) |
| `fixer` | branch | No `planning`: a fix that needs the plan changed reports `blocked`, which escalates to a person (LOG 524) |
| `reviewer` | none | `context: none` in its standard steps, so it judges independently. Mapped to a different, ideally stronger, model than the implementer in the example organisation configuration; the engine records both models |
| `triager` | none | — |
| `conflict_resolver` | branch | — |

These replace FF's `orchestrator`, `worker` and `validator`, which mixed role
and permission.

### 6.2 Artifact types

| Type | Evidence | Content |
|---|---|---|
| `requirements` | No | Requirements with ids, `supports`, `owner`, behaviour (FF's verification plan) |
| `delivery_plan` | No | Acceptance criteria with `supports`, `owner` and verification methods (FF's delivery plan) |
| `evidence_claims` | No | The implementer's mapping from methods to test identities |
| `work_list` | No | Child units of work (tickets, epics), each with its one repository and its parameters, for `plan.expand` |
| `findings_report` | No | Findings from a reviewer, with fingerprint fields, severity, blocking and basis; and `summary`, the reviewer's `verdict` (one or two sentences) and what it `checked` (files, behaviours, criteria, commands run). `summary` is optional in the type, so the ledger view the engine stages in this shape, external sources and older reports stay valid; std's `review_change` task and review skill require it, with or without findings. It is posted on the pull request (`docs/04` section 7.2) and shown in the review report; a report without one shows "not recorded" (LOG 574) |
| `triage` | No | Per finding: new state, reason, and "regression test not applicable" with a reason where claimed |
| `contract` | No | A parent's interface or behaviour contract for its children |
| `test_results`, `analysis_results`, `check_results`, `merge_record`, `revert_record`, `validation_report`, `trace_report` | Yes | Produced only by engine actions |

A revised `requirements`, `delivery_plan`, `work_list` or `contract` (in its
front matter) may list `changes`: what changed from the previous revision and
why. Planners fill it only on a revision, and the approval prompts ask the
person to check it (LOG 508).

### 6.3 Fragments

| Fragment | Steps | Parameters | Exits |
|---|---|---|---|
| `baseline` | `scm.catch_up`, so a work branch an earlier run left has what has merged since, such as a dependency's work; `test.run` and `analysis.run` with `baseline: true` | `tier_tags` (default all) | `done` |
| `plan_and_validate` | Planner agent producing `requirements` and `delivery_plan`; `artifact.validate` with `requirement_support`, `requirement_ownership` or `requirement_inheritance` (by level), `verification_method_support`; on `invalid` back to the planner. The planner consumes its own previous `requirements` and `delivery_plan` (`from: previous`) and the implementer's claims, so a re-entry revises the last plan rather than starting again (LOG 508) | `planner_task`, `planner_role`, `subject_id`, `level_validators` | `planned` |
| `standard_review` | `for_each` over `angles` (default: correctness, design, tests, security, specification) of a reviewer agent step, each judging the net diff at `HEAD` against the ledger view (`findings_ledger`, so a repeat names the finding it repeats in `same_as`) and producing a `findings_report` (LOG 516); `findings.record` for each; a reviewer with `changed_files_unread > 0` re-runs | `spec_refs`, `angles`, `reviewer_task`, `reviewer_role`, `reopen_on` (set to `code_change`) | `reviewed` |
| `fix_loop` | Triager agent producing `triage`; `findings.triage`, allowing the triager only `open`, `declined` and `escalated`, with an `invalid` triage back to its producer, and an escalation or a declined blocking or demonstrated finding (outputs `escalated`, `declined_blocking`, `declined_demonstrated`) to a person's triage decision (`findings.triage` with `complete` and `person_decides` naming all three classes), applied as that person (LOG 248); out by `cleared` when no finding is open after the triager's or the person's triage, which come before any fixer in the pass, so no code changed (LOG 503, 518); fixer agent, which a `fixed` report with no commit sends to a person; a verifying reviewer checking the fix against the original finding on the full diff, the only step that may set `fixed`, skipped when nothing is open (the fixer was sent back by the re-test or validation, LOG 517); `test.run` on the fix, its results kept on failure for the fixer; `artifact.validate` with `tests_added`; out by `fixed` | `fixer_task`, `triager_task`, `verifier_task`, `fixer_role`, `triager_role`, `reviewer_role` (the verifier's), `tier_tags` | `fixed`, `cleared`, `escalated` |
| `verify_and_review` | `test.run`; `analysis.run`; failures, with their results, to a repair agent and back (LOG 517); `standard_review`; then the merge bar: `findings.repeat_fixes > 0` escalates, `findings.open_blocking > 0` goes to `fix_loop`, and back to the tests after `fixed`, or on past the merge bar after `cleared` (nothing changed to re-test or re-review); then `artifact.validate` with `verification_satisfaction`, after the review because satisfaction needs the reviewer's verdict on the claims (LOG 64) | `tier_tags`, `spec_refs`, `angles`, `reviewer_task`, `fixer_task`, `triager_task`, `verifier_task`, `repair_task`, `reviewer_role`, `fixer_role` (the fixer's and repair's), `triager_role`, `check_satisfaction` (an epic sets `false`) | `ready`, `escalated` |
| `merge_into_parent` | `scm.pull_request`; optionally `findings.record` from an external source; `ci.checks`; `scm.catch_up`; re-test and re-check if `changed`; `scm.merge`; `base_moved` back to catch-up, with catch-up, re-test and checks allowed 12 attempts so races are bounded by `limits.races` (LOG 61); `conflict` to a conflict-resolver agent; failed checks, with their logs, to a repair agent, which a `repaired` report with no commit sends to a person, so reviewers do not run again on unchanged code (LOG 593). Anything needing verification again leaves by `reverify` | `repository`, `squash`, `engine_can_merge`, `tier_tags`, `external_findings` (optional), `conflict_resolver_role`, `conflict_resolver_task`, `fixer_role` (the repair agent's), `repair_task` | `merged`, `declined`, `reverify` (no class: the caller routes it to its verification) |
| `plan_children` | Planner producing a `work_list` and child-level requirements, revising its previous ones (`from: previous`) when re-entered (LOG 508); validation; an approval decision that ratifies them; `plan.expand` into a `parallel` of `run.child`, which runs each child once those it depends on have merged (`docs/03` section 8.1). Expanding again adds only new or changed items, and re-runs only children that have not succeeded (`docs/03` section 10.4) | `planner_task`, `planner_role`, `child_template`, `child_requirements_type`, `approval_type`, `child_parameters`, `max_concurrency` | `completed`, `any_failed` |
| `trace` | `artifact.validate` with `requirement_trace`, producing a `trace_report` | `requirements` (the artifact to trace) | `traced` |
| `deliver_in_order` | A `for_each` chain of `merge_into_parent` per repository; `delivery.report`; on `partial`, a decision offering retry, fix forward or revert | `repositories`, `squash`, `engine_can_merge`, `tier_tags`, `conflict_resolver_role`, `conflict_resolver_task`, `fixer_role`, `repair_task` | `delivered`, `partial` |
| `ticket_flow` | The body of `ticket_delivery` (section 6.4) | `ticket_id`, `engine_can_merge`, `ticket_angles`, and with std's defaults the role and task of each agent step it reaches: `planner_role`, `planner_task`, `implementer_role`, `implementer_task`, `reviewer_role`, `reviewer_task`, `verifier_task`, `triager_role`, `triager_task`, `fixer_role`, `fixer_task`, `repair_task`, `conflict_resolver_role`, `conflict_resolver_task` | `merged`, `declined` |
| `epic_flow` | The body of `epic_delivery` | `epic_name`, `engine_can_merge`, `epic_angles`, `designer_role`, `design_task`, `planner_role`, `planner_task`, `child_template` (default `std:templates/ticket_delivery`), and the review, fix and conflict parameters of `ticket_flow` | `merged`, `declined` |
| `project_flow` | The body of `project_delivery` | `project_name`, `planning_repository`, `planner_role`, `planner_task`, `child_template` (default `std:templates/epic_delivery`), `conflict_resolver_role`, `conflict_resolver_task`, `fixer_role`, `repair_task` | `delivered`, `partial`, `abandoned` |

Every role and task a fragment's agent steps name is a `reference` parameter defaulting to std's item, and a
fragment that uses another passes its own through, so binding one at a `*_flow` fragment reaches every step
that uses it (section 4.1).

### 6.4 Templates

Each `*_delivery` template is a wrapper (`docs/03` section 11.1) of the matching `*_flow` fragment (section 6.3):
its `metadata`, `parameters` and `budget`, and routes from the fragment's exits to the run's end. The shapes below
are the fragments' steps, whose ids the templates keep. `quick_ticket` holds its own few steps.

| Template | Level | Shape |
|---|---|---|
| `ticket_delivery` | ticket | `baseline`; `plan_and_validate`; spec approval (auto-resolvable); implement; `verify_and_review`; `trace`, a top-level `artifact.validate` step with `requirement_trace` on `requirements` producing `trace_report` and `trace_validation`, both of whose outcomes go on, so a gap is shown in the merge popup and the review report and does not block, since `verify.satisfaction` has already required every criterion's tests to pass (unlike the epic's `trace`, it is not protected; LOG 575); `merge_into_parent`. An implementer's `blocked` goes back to the planner, without `clean_up`, bounded by the planner's attempts (LOG 507). The implementer may propose a patch to its run, each approved by a person (LOG 524). Works standalone (parent branch is the default branch) or as a child. Parameter `ticket_id` is its `metadata.tracker_parameter`: a standalone ticket's tracker issue is `ticket_id`, read and staged for its agents, and a ticket the tracker does not have stops the planner for a person (LOG 501); a child's is the issue its epic's work list names, if any. Parameter `engine_can_merge`, default `false`, so a standalone ticket passes F1 in a default organisation; `epic_delivery` passes `true` to its tickets |
| `quick_ticket` | ticket | For a small ticket delivered on its own: `baseline`; implement, from the ticket itself; `verify_and_review` with `check_satisfaction: false`; `merge_into_parent`. Two agent calls when nothing goes wrong, the implementer and one reviewer; failed tests, a blocking finding and failed CI go through the same repair and fix steps as in `ticket_delivery`. There is no plan, so no specification approval, claims check or trace. Do not use it for an epic's tickets: the epic's `trace` needs their plans and claims. `ticket_id`, `engine_can_merge` and the merge approval are as in `ticket_delivery` |
| `epic_delivery` | epic | `baseline`; design and contract, validated, the designer revising its previous ones when re-entered (LOG 508); `plan_children` (tickets); the epic's own `verify_and_review` over the combined branch with the tickets' ledgers as prior findings; `trace`; `merge_into_parent`. `epic_name` is a scope id, not a tracker key, so it names no tracker parameter: a standalone epic's ticket is the start request's `tracker_issue`. Parameter `engine_can_merge`, default `false`; `project_delivery` passes `true` |
| `project_delivery` | project | An interactive session for the project's requirements and architecture; approval that ratifies them; `plan_children` (epics); integration tests when the epic plan says they are needed; tests on each repository's project head; `trace`; `deliver_in_order` into the default branch, where by default a person approves each merge (F1) |

**Review angles.** Each angle is one reviewer agent, run again on every review pass. They are chosen when a run
starts, in the console's start form or with `ff run start ... --param 'ticket_angles=[correctness, security]'`:

| Parameter | On | Default |
|---|---|---|
| `ticket_angles`: each ticket's review | `ticket_delivery`, `epic_delivery`, `project_delivery` | `correctness`, `tests`, `specification` |
| `ticket_angles` | `quick_ticket` | `correctness` |
| `epic_angles`: each epic's own review of its combined branch | `epic_delivery`, `project_delivery` | `correctness`, `design`, `tests`, `security`, `specification` |

A ticket is judged against its own criteria and claimed tests, which its epic's review is not given. Design and
security are judged once, on the epic's combined branch. A ticket delivered on its own has no epic review, so give
it those two where they matter. Only the ticket's and the epic's own templates give a default: a parent
that is not given one passes nothing, and its child's default applies (`docs/03` section 9.2). A project has no
review of its own. `review_change` says what to ask for these five angles; another name is accepted, and its
reviewer has only the name to go by. Give at least one: with an empty list nobody reviews, and a ticket whose
criteria need a reviewer's verdict cannot then be satisfied.

A ticket or an epic delivers one repository: a run over several is refused at start, naming `project_delivery`
(`metadata.multi_repository_template`, `docs/03` section 1), and a `work_list` item takes one.

Budget: `project_delivery` sets `budget.max_work_items: 20`, within the organisation's
ceiling.

### 6.5 Default policies moved out of the engine

Each default below was an engine rule in the first design (RW4) and is now set
by the standard library. The last column says how to change it.

| Policy | Where in `std` | To change |
|---|---|---|
| The merge bar: no open blocking finding | The guard in `verify_and_review` | Change the guard, for example to also require `open == 0` |
| A reviewer records a verdict and what it checked, even with no findings, and the review summary is posted on the pull request | Step 8 of `review_change`'s procedure, and `scm.pull_request`'s `post_review` (default `true`), which `merge_into_parent` leaves unset | Edit the task; set `post_review: false` on `open_pr` in a copy of `merge_into_parent`, or by an `amend` (`docs/03` section 10) |
| A ticket's requirement trace is informational | `ticket_flow`'s `trace` routes both outcomes to `deliver` | Route `invalid` to escalate |
| A demonstrated bug blocks; a reasoned finding does not | The reviewer task's rule for setting `blocking`: demonstrated means a command run and its output | Edit the reviewer task |
| A review judges the code at `HEAD`, not the commits that led to it | The reviewer, verifier and triager tasks | Edit the tasks, for a ticket about history |
| A fix adds a regression test, unless the triage says why not | The fixer task, and `tests_added` in `fix_loop` | Remove the validator from the fragment |
| A person decides every escalation, and every decline of a blocking or a demonstrated finding | `person_decides` on `fix_loop`'s `apply_person_triage`, and `apply_triage`'s guard on the matching outputs | Name fewer classes in `person_decides` and drop their outputs from the guard; the API's "needs a person" follows `person_decides` |
| A fixed or declined finding reopens only when its code changes | `reopen_on: code_change` in `standard_review` | Set `reopen_on` |
| A finding fixed twice and raised again escalates | The `findings.repeat_fixes` guard in `verify_and_review` | Change or remove the guard |
| The reviewer reads every changed file | The `changed_files_unread` guard in `standard_review` | Narrow or remove it for a specialised review |
| A merge conflict goes to an agent first | `merge_into_parent` | Route `conflict` to a decision instead |
| An implementer's `blocked` goes back to the planner, keeping the branch | The `blocked` route on `ticket_flow`'s `implement` | Route it to escalate, or add `clean_up` |
| A person approves every agent patch | `review: required` on each std `planning` grant | Set `review: auto`; a patch that touches protected content (F3), or adds or replaces a step with wider `planning` than its proposer's, still needs a person (`docs/05` section 6) |
| Squash tickets into the epic; plain merges above | `with: { squash: ... }` on each `*_flow` fragment's `merge_into_parent` | Change the parameter |
| Delivery to `main` once, at project level | `project_flow` | Use `merge_into_parent` at epic level instead |
| Which angles review a ticket and an epic | The `ticket_angles` and `epic_angles` defaults of the templates (section 6.4) | Give them at run start, or change the default in a wrapper template |
| Which role and task each agent step uses, and which template each child runs | The `*_role`, `*_task` and `child_template` parameters of the `*_flow` fragments, with std's items as defaults | Bind one in a wrapper template of the organisation's own (section 4.1) |

---

## 7. Open questions

| # | Question | Recommendation |
|---|---|---|
| 1 | Is the `git` library source fetched by the API at run start acceptable for the enterprise profile, where the API may not reach every repository host? | Yes, with `package` as the fallback for hosts the API cannot reach. `package` is not in version 1 (LOG 287), so until it is, a library the API cannot fetch is copied to a `directory` or a reachable `git` repository |

Judgement calls made in this document are in `docs/LOG.md`, entries 38 to 42.
