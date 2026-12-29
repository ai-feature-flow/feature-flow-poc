import type { Schema } from "../api/client";

/** What a step is doing, in words: "running", "waiting: gate". */
const doingOf = (status: string): string => (status.startsWith("waiting(") ? `waiting: ${status.slice(8, -1).replaceAll("_", " ")}` : status.replaceAll("_", " "));

function Steps({ label, ids, plan }: { label: string; ids: readonly string[]; plan?: Schema<"PlanView"> | null }) {
  if (ids.length === 0) return null;
  return (
    <>
      <p>
        {label} ({ids.length}):
      </p>
      <ul aria-label={label}>
        {ids.map(id => {
          const step = plan?.steps.find(s => s.id === id);
          return (
            <li key={id}>
              <span class="ff-mono">{id}</span>
              {step && ` (${step.form === "parallel" || step.form === "chain" ? "its branches" : doingOf(step.status)})`}
              {step?.child_run_id && <>, and its child run <span class="ff-mono">{step.child_run_id}</span></>}
            </li>
          );
        })}
      </ul>
    </>
  );
}

/**
 * What the engine says an action would do besides, for the person to confirm (ErrorResponse's `confirm`): the protected
 * steps it leaves unrun and what it cancels. The console only words it; `plan` adds what each cancelled step is doing.
 */
export function Impact({ impact, plan }: { impact: Schema<"ImpactView">; plan?: Schema<"PlanView"> | null }) {
  return (
    <div role="note" aria-label="To confirm">
      <Steps label="Protected steps left unrun" ids={impact.skips} />
      <Steps label="Cancelled" ids={impact.cancels} plan={plan} />
    </div>
  );
}
