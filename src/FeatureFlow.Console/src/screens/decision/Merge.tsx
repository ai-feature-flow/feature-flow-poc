import { api, read, type Schema } from "../../api/client";
import { runKey, useLive } from "../../api/live";
import * as links from "../../app/links";
import { AnswerBar, clock } from "./AnswerBar";
import { listOf, textOf, useDocument } from "./documents";
import { effectOf, gateAnswers, routeOf } from "./Gate";
import type { DecisionProps } from "./kinds";

type Artifact = Schema<"ArtifactView">;

const isType = (a: Artifact, type: string) => a.type?.endsWith(`/${type}`) === true || a.type === type || a.name === type;

/** The latest artifact of `type` (the highest execution, then the latest written). */
const latest = (artifacts: readonly Artifact[], type: string): Artifact | undefined =>
  artifacts.filter(a => isType(a, type)).sort((a, b) => a.execution - b.execution || a.at.localeCompare(b.at)).at(-1);

/**
 * What proves the run's criteria: the latest trace report (std:fragments/trace, or a ticket's `trace` step) in the run or
 * its nearest ancestor that has one, and the run's own delivery plan for its criteria when none has.
 * A quick_ticket run has neither.
 */
function useEvidence(runId: string) {
  return useLive([runKey(runId)], async () => {
    let trace: { runId: string; ref: string } | null = null;
    let deliveryPlan: string | null = null;
    let id: string | null = runId;
    for (let depth = 0; id !== null && depth < 6 && trace === null; depth++) {
      const { artifacts } = await read(api.GET("/runs/{id}/artifacts", { params: { path: { id } } }));
      const found = latest(artifacts, "trace_report");
      if (found) trace = { runId: id, ref: found.ref };
      if (depth === 0) deliveryPlan = latest(artifacts, "delivery_plan")?.ref ?? null;
      if (trace === null) id = (await read(api.GET("/runs/{id}", { params: { path: { id } } }))).run.parent_run_id;
    }
    const { findings } = await read(api.GET("/runs/{id}/findings", { params: { path: { id: runId } } }));
    return { trace, deliveryPlan, open: findings.filter(f => f.state === "open" || f.state === "escalated").length };
  });
}

const passed = (c: Schema<"CheckView">) => c.conclusion === "success" || c.conclusion === "neutral" || c.conclusion === "skipped";

function Tick({ ok, children }: { ok: boolean | null; children: string }) {
  return <span class={ok === null ? "ff-dec-muted" : ok ? "ff-dec-ok" : "ff-dec-warn"}>{ok === null ? "–" : ok ? "✓" : "✗"} {children}</span>;
}

function PullRequest({ pr }: { pr: Schema<"PullRequestView"> }) {
  const state = [pr.state, pr.draft ? "draft" : "not draft", pr.mergeable === null ? null : pr.mergeable ? "mergeable" : "not mergeable"].filter(Boolean).join(", ");
  return (
    <>
      <div class="ff-dec-facts4">
        <div>
          <div class="ff-dec-k">Pull request</div>
          <a href={links.external(pr.url)} target="_blank" rel="noreferrer noopener">
            #{pr.number} ↗
          </a>{" "}
          {state}
        </div>
        <div>
          <div class="ff-dec-k">Branches</div>
          <span class="ff-mono">
            {pr.head} → {pr.base}
          </span>
        </div>
        <div>
          <div class="ff-dec-k">Head</div>
          <span class="ff-mono">{pr.head_revision.slice(0, 7)}</span>
        </div>
        <div>
          <div class="ff-dec-k">Size</div>
          {pr.additions === null ? (
            "–"
          ) : (
            <>
              <span class="ff-dec-ok">+{pr.additions}</span> <span class="ff-dec-bad">−{pr.deletions ?? 0}</span> in {pr.changed_files ?? pr.files.length} {(pr.changed_files ?? pr.files.length) === 1 ? "file" : "files"}
            </>
          )}
        </div>
      </div>
      <p class="ff-dec-muted">Title: {pr.title}</p>
      {pr.files.length > 0 && (
        <table class="ff-dec-table ff-dec-files" aria-label="Files">
          <thead>
            <tr>
              <th>File</th>
              <th>+</th>
              <th>−</th>
              <th>Status</th>
            </tr>
          </thead>
          <tbody>
            {pr.files.map(f => (
              <tr key={f.path}>
                <td class="ff-mono">{f.path}</td>
                <td class="ff-dec-ok">{f.additions}</td>
                <td class="ff-dec-bad">{f.deletions}</td>
                <td>{f.status}</td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </>
  );
}

const MERGE_ANYWAY = "Merge anyway";

/**
 * A merge decision (design-v2 s4.5, mock-up 04): Approve merge · Reject… · Open pull request ↗ · Open review report ⧉ (in a
 * window of its own, to read beside the pull request) · ticks; or, where evidence is missing, Check again · Merge anyway… · Reject…; what Approve does (the engine merges the
 * commit the decision names); the decision as the engine put it, with why an earlier try did not merge; the pull request (A5) with its files and checks; the engine's own checks; each requirement's trace to tests, or the criteria
 * marked "no trace in this run".
 */
export function Merge({ runId, tree, wait, detail, plan, context }: DecisionProps) {
  const pr = wait.pull_request ?? null;
  const evidence = useEvidence(runId);
  const trace = useDocument(evidence.data?.trace?.runId ?? runId, evidence.data?.trace?.ref);
  const delivery = useDocument(runId, evidence.data?.trace ? null : evidence.data?.deliveryPlan);
  const traced = listOf(trace.doc?.data, "requirements");
  const criteria = listOf(delivery.doc?.data, "acceptance_criteria");
  const engineChecks = detail.timeline.filter(t => t.kind === "completed" && t.step_id.startsWith("verify."));
  // The engine merges on the answer to its own merge step; a workflow's decision step on this view only routes the run.
  const routes = plan?.steps.find(s => s.id === wait.step_id)?.form === "decision";
  const merged = routeOf(plan, wait.step_id, "merged");
  const again = routeOf(plan, wait.step_id, "checks_failed");

  const ci = pr === null || pr.checks.length === 0 ? null : pr.checks.every(passed);
  const upToDate = pr?.mergeable_state ? pr.mergeable_state !== "behind" && pr.mergeable_state !== "dirty" : null;
  const open = evidence.data?.open ?? null;
  const anyway = wait.choices.includes("merge_anyway");
  const mayMergeAnyway = detail.overrides_allowed.includes("merge_anyway");
  const proved = evidence.data?.trace ? traced.length > 0 && traced.every(r => r.traced === true) : null;

  return (
    <AnswerBar
      runId={runId}
      wait={wait}
      context={context}
      answers={gateAnswers(
        wait,
        plan,
        choice => (routes ? effectOf(plan, wait.step_id, choice) : choice === "reject" ? "The merge is declined." : "The engine merges it without the evidence listed below."),
        routes ? {} : { approve: "Approve merge", reject: "Reject", merge_anyway: MERGE_ANYWAY, check_again: "Check again" },
      ).map(a => (a.label === `${MERGE_ANYWAY}…` && !mayMergeAnyway ? { ...a, disabled: "Merging without evidence needs merge_anyway (admin)" } : a))}
      aside={
        <>
          {pr && (
            <a class="ff-btn ff-btn-ghost" href={links.external(pr.url)} target="_blank" rel="noreferrer noopener">
              Open pull request ↗
            </a>
          )}{" "}
          <button type="button" class="ff-btn ff-btn-ghost" title="Opens in a window of its own" onClick={() => links.openWindow(links.review(tree ?? runId, runId, tree === undefined), `review:${runId}`)}>
            Open review report ⧉
          </button>{" "}
          <span class="ff-dec-ticks" aria-label="Ticks">
            <Tick ok={ci}>CI passed</Tick> · <Tick ok={upToDate}>{`up to date with ${pr?.base ?? "its base"}`}</Tick> ·{" "}
            <Tick ok={open === null ? null : open === 0}>{`${open ?? "–"} open findings`}</Tick> · <Tick ok={proved}>every criterion proved</Tick>
          </span>
        </>
      }
      note={
        !routes && <p>
          {anyway ? (
            <>
              This commit lacks evidence the merge needs. <b>Check again</b> sends the run where its workflow sends failed checks{again ? ` (${again})` : ""}.{" "}
              <b>{MERGE_ANYWAY}</b>, for an administrator with a reason, makes the engine merge the commit named below, and no other
            </>
          ) : (
            <>
              <b>Approve</b> makes the engine merge the commit named below, and no other
            </>
          )}
          {merged ? `; the run then goes on to ${merged}` : ""}. If the code host refuses, you are asked again with its reason. Merging the pull
          request on the code host works too.
        </p>
      }
    >
      <p class="ff-dec-text">{wait.prompt}</p>
      {pr && (
        <>
          <h3>Pull request</h3>
          <PullRequest pr={pr} />
        </>
      )}
      <div class="ff-dec-two">
        <div>
          <h3>CI{pr ? ` on ${pr.head_revision.slice(0, 7)}` : ""}</h3>
          {pr === null || pr.checks.length === 0 ? (
            <p class="ff-dec-muted">No checks read.</p>
          ) : (
            <table class="ff-dec-table" aria-label="Checks">
              <tbody>
                {pr.checks.map(c => (
                  <tr key={c.name}>
                    <td>
                      <Tick ok={c.conclusion === null ? null : passed(c)}>{c.name}</Tick>
                    </td>
                    <td>{c.conclusion ?? c.state}</td>
                    <td>
                      {c.url && (
                        <a href={links.external(c.url)} target="_blank" rel="noreferrer noopener">
                          log ↗
                        </a>
                      )}
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
          {pr && <p class="ff-dec-muted">Read {clock(pr.read_at)} by {pr.step_id}.</p>}
        </div>
        <div>
          <h3>Engine's own checks</h3>
          {engineChecks.length === 0 ? (
            <p class="ff-dec-muted">None recorded.</p>
          ) : (
            <table class="ff-dec-table" aria-label="Engine checks">
              <tbody>
                {engineChecks.map(t => (
                  <tr key={t.sequence}>
                    <td>{t.step_id}</td>
                    <td>{t.detail ?? "completed"}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
        </div>
      </div>
      <h3>Each criterion and its proof</h3>
      {evidence.data?.trace ? (
        <table class="ff-dec-table" aria-label="Trace">
          <thead>
            <tr>
              <th>Requirement</th>
              <th>Tests</th>
              <th>Result</th>
            </tr>
          </thead>
          <tbody>
            {traced.map(r => (
              <tr key={textOf(r.id)}>
                <td class="ff-mono">{textOf(r.id)}</td>
                <td class="ff-mono">
                  {(Array.isArray(r.tests) ? r.tests : []).map(t => (
                    <div key={textOf(t)}>{textOf(t)}</div>
                  ))}
                </td>
                <td>{r.traced === true ? <span class="ff-dec-ok">proved</span> : <span class="ff-dec-warn">{(Array.isArray(r.gaps) ? r.gaps : []).map(textOf).join("; ") || "not proved"}</span>}</td>
              </tr>
            ))}
          </tbody>
        </table>
      ) : (
        <>
          <p class="ff-dec-muted">
            No trace in this run: its plan has no requirement trace step, as in a quick_ticket run,
            or the step has not run yet. The criteria:
          </p>
          {criteria.length === 0 ? (
            <p class="ff-dec-muted">No criteria recorded.</p>
          ) : (
            <table class="ff-dec-table" aria-label="Criteria">
              <tbody>
                {criteria.map(c => (
                  <tr key={textOf(c.id)}>
                    <td class="ff-mono">{textOf(c.id)}</td>
                    <td>{textOf(c.title)}</td>
                    <td class="ff-dec-muted">no trace in this run</td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
        </>
      )}
    </AnswerBar>
  );
}
