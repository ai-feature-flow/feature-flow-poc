import { useId, useState } from "preact/hooks";
import { ApiError, api, read, type Schema } from "../../../api/client";
import { invalidate, runKey, useLive } from "../../../api/live";
import * as links from "../../../app/links";
import { Busy } from "../../../ui/Busy";
import { ErrorBox } from "../../../ui/ErrorBox";
import { Reason, reasonOf } from "../../../ui/Reason";
import { StepPicker } from "../../decision/StepPicker";
import { isActive } from "../tree/model";

/** Why a run cannot be restarted (POST /runs/{id}/restart refuses the same), or undefined when it can. */
export function notRestartable(detail: Schema<"RunDetail">): string | undefined {
  const { run } = detail;
  if (isActive(run)) return "the run has not ended";
  if (run.parent_run_id !== null) return "restart the run at the top of its tree";
  if (run.restarted_as) return `already restarted, as ${run.restarted_as}`;
  return detail.overrides_allowed.includes("restart") ? undefined : "you may not restart this run";
}

/** Where a restart most likely begins: the first step that neither ended nor waits to start, else the last that ended. */
const stoppedAt = (steps: readonly Schema<"PlanStepView">[]): string =>
  (steps.find(s => s.status !== "pending" && !s.status.startsWith("done(")) ?? steps.filter(s => s.status !== "pending").pop() ?? steps[0])?.id ?? "";

/**
 * Restart an ended run: a new run, linked to it, that goes on with its work branch, artifacts and library versions from the
 * step chosen (`choose`), or from the first (Re-run). Once it has started, its page opens.
 */
export function Restart({ runId, choose, onDone }: { runId: string; choose: boolean; onDone: () => void }) {
  const plan = useLive([runKey(runId)], async () => (choose ? ((await read(api.GET("/runs/{id}/plan", { params: { path: { id: runId } } }))) ?? null) : null));
  const [picked, setPicked] = useState<string>();
  const [reason, setReason] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<Error>();
  const id = useId();
  if (plan.data === undefined) return plan.error ? <ErrorBox error={plan.error} /> : <Busy />;
  const step = picked ?? stoppedAt(plan.data?.steps ?? []);
  // As at a start, the API answers 409 only where a default branch is unprotected, which the person may accept.
  const acceptable = error instanceof ApiError && error.status === 409;

  const submit = async (e: SubmitEvent) => {
    e.preventDefault();
    setBusy(true);
    setError(undefined);
    try {
      const started = await read(
        api.POST("/runs/{id}/restart", {
          params: { path: { id: runId } },
          body: { step_id: choose ? step : null, reason: reasonOf(reason), accept_unprotected: e.submitter?.getAttribute("name") === "accept" },
        }),
      );
      await invalidate([runKey(runId), "runs"]);
      onDone();
      location.hash = links.run(started.run_id);
    } catch (failure) {
      setError(failure instanceof Error ? failure : new Error(String(failure)));
      setBusy(false);
    }
  };

  return (
    <form class="ff-restart" onSubmit={submit}>
      <p>
        A new run goes on from this one{choose ? "" : ", from its first step"}. It keeps the work branch, the artifacts and the library versions; attempts are counted
        afresh.
      </p>
      {choose && (
        <p>
          <label for={id}>Begin at</label> <StepPicker id={id} plan={plan.data} value={step} onChange={setPicked} />
        </p>
      )}
      <Reason value={reason} onInput={setReason} />
      {error && <ErrorBox error={error} />}
      <p>
        <button type="submit" class="ff-btn" disabled={busy || (choose && step === "")}>
          {choose ? "Restart" : "Re-run"}
        </button>
        {acceptable && (
          <button type="submit" name="accept" class="ff-btn" disabled={busy}>
            Accept and {choose ? "restart" : "re-run"}
          </button>
        )}
      </p>
    </form>
  );
}
