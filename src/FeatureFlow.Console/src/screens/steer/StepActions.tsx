import type { Schema } from "../../api/client";
import { usePopup } from "../../app/popup";
import { Menu, type MenuItem } from "../../ui/Menu";
import { type ActionKey, refusal, useActions } from "./actions";
import { type SteerKind, SteerForm, titleOf } from "./SteerForm";
import "./steer.css";

type Step = Schema<"PlanStepView">;

/**
 * A step's Steer ▾ and Edit step (design-v2 s4.4), shown only in the step's detail, never on tree rows. Steer ▾: pause
 * before (or clear the breakpoint), skip, grant attempts, go to a step and re-plan (on a live run, cancelling what runs;
 * build-console-b2 plan s1.2). Edit step: amend the step's parameters or limits for its next attempt, change its role, or
 * add instructions to its next prompt (plan s1.3). Each opens a form that previews its consequence and takes a reason; one
 * the API says is refused now is disabled with its reason.
 */
export function StepActions({ runId, plan, step }: { runId: string; plan: Schema<"PlanView">; step: Step }) {
  const popups = usePopup();
  const { data: actions, error } = useActions(runId);
  const unknown = actions ? undefined : (error?.message ?? "asking the run what it takes now…");
  const why = (key: ActionKey) => unknown ?? refusal(actions, key, step.id);
  // A move chooses its target in the form, so it is refused only where every step is.
  const whyMove = (key: "go_to" | "replan") => (plan.steps.every(s => refusal(actions, key, s.id)) ? why(key) : unknown);
  const edits = [why("amend"), why("change_role"), why("instruct")];
  const whyEdit = edits.every(e => e !== undefined) ? edits[0] : undefined;

  const steer = (kind: SteerKind) =>
    actions && popups.open(<SteerForm runId={runId} plan={plan} step={step} kind={kind} actions={actions} />, { label: titleOf(kind, step) });
  const item = (kind: SteerKind, label: string, refused: string | undefined): MenuItem => ({
    label,
    disabled: refused !== undefined,
    note: refused,
    onSelect: () => steer(kind),
  });

  return (
    <span class="ff-step-actions">
      <Menu
        label="Steer"
        items={[
          item("breakpoint", step.breakpoint ? "Clear the breakpoint" : "Pause before", why("breakpoint")),
          item("skip", "Skip", why("skip")),
          item("grant_attempts", "Grant attempts", why("grant_attempts")),
          item("go_to", "Go to a step…", whyMove("go_to")),
          item("replan", "Re-plan…", whyMove("replan")),
        ]}
      />{" "}
      <button type="button" class="ff-btn ff-btn-ghost" disabled={whyEdit !== undefined} title={whyEdit} onClick={() => steer("edit")}>
        Edit step
      </button>
    </span>
  );
}
