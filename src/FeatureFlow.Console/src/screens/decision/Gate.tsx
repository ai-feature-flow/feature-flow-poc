import { useState } from "preact/hooks";
import type { Schema } from "../../api/client";
import { ArtifactLink } from "../../app/viewer";
import { type Answer, AnswerBar, ReasonForm } from "./AnswerBar";
import type { DecisionProps } from "./kinds";

/** Where the plan routes a decision's outcome, when the plan is loaded and says. */
export const routeOf = (plan: Schema<"PlanView"> | null, stepId: string, choice: string): string | null =>
  plan?.steps.find(s => s.id === stepId)?.outcomes.find(o => o.name === choice)?.route ?? null;

/** What a decision step's choice does: where the plan routes it, else how the step ends. */
export function effectOf(plan: Schema<"PlanView"> | null, stepId: string, choice: string): string {
  const route = routeOf(plan, stepId, choice);
  return route ? `The run goes on to ${route}.` : `${stepId} ends ${choice}.`;
}

/** The artifacts an answer with `choice` must give: those the waiting step produces on that outcome, as its plan declares. */
export const producedOn = (plan: Schema<"PlanView"> | null, stepId: string, choice: string): readonly string[] =>
  plan?.steps.find(s => s.id === stepId)?.outcomes.find(o => o.name === choice)?.produces ?? [];

/** An outcome's form: the text of each artifact it must give, and its reason. */
function OutcomeForm({ does, verb, failure, busy, artifacts, onSend }: {
  does: string;
  verb: string;
  failure: boolean;
  busy: boolean;
  artifacts: readonly string[];
  onSend: (reason: string | null, texts: Record<string, string>) => void;
}) {
  const [texts, setTexts] = useState<Record<string, string>>({});
  return (
    <ReasonForm
      does={does}
      verb={verb}
      tone={failure ? "danger" : "primary"}
      required={failure}
      incomplete={artifacts.some(name => !texts[name]?.trim())}
      busy={busy}
      onSend={reason => onSend(reason, texts)}
    >
      {artifacts.map(name => (
        <textarea
          key={name}
          class="ff-mono"
          aria-label={name}
          rows={8}
          placeholder={`${name}, as text (required)`}
          value={texts[name] ?? ""}
          onInput={e => {
            const text = e.currentTarget.value;
            setTexts(t => ({ ...t, [name]: text }));
          }}
        />
      ))}
    </ReasonForm>
  );
}

/**
 * A gate's outcomes as answers: one that routes the step as a failure (the wait's `reason_required`), or on which the step
 * produces artifacts, opens a form for the reason and their text; the rest are sent at once. `labels` renames choices ("approved" → "Approve").
 */
export function gateAnswers(
  wait: Schema<"WaitView">,
  plan: Schema<"PlanView"> | null,
  does: (choice: string) => string,
  labels: Record<string, string> = {},
): Answer[] {
  let primary = false;
  return wait.choices.map(choice => {
    const label = labels[choice] ?? choice;
    const failure = wait.reason_required.includes(choice);
    const artifacts = producedOn(plan, wait.step_id, choice);
    const tone = failure ? ("danger" as const) : primary ? undefined : ("primary" as const);
    if (!failure) primary = true;
    if (!failure && artifacts.length === 0) return { label, tone, body: { outcome: choice } };
    return {
      label: `${label}…`,
      tone,
      form: (send, busy) => (
        <OutcomeForm
          key={choice}
          does={does(choice)}
          verb={label}
          failure={failure}
          busy={busy}
          artifacts={artifacts}
          onSend={(reason, texts) => send({ outcome: choice, reason, ...(artifacts.length > 0 && { artifacts: texts }) })}
        />
      ),
    };
  });
}

/** The artifacts the waiting step consumed, each a link to it. */
export function Consumed({ runId, wait }: { runId: string; wait: Schema<"WaitView"> }) {
  if (wait.consumed.length === 0) return null;
  return (
    <ul class="ff-dec-consumed" aria-label="Consumed">
      {wait.consumed.map(c => (
        <li key={c.key}>{c.ref === null ? c.name : <ArtifactLink target={{ runId, reference: c.ref, name: c.name }} />}</li>
      ))}
    </ul>
  );
}

/** Any other gate: its outcomes, each beside where the plan routes it; the prompt and what the step consumed. */
export function Gate({ runId, wait, plan, context }: DecisionProps) {
  const does = (choice: string) => effectOf(plan, wait.step_id, choice);
  return (
    <AnswerBar runId={runId} wait={wait} context={context} answers={gateAnswers(wait, plan, does)}>
      <p class="ff-dec-text">{wait.prompt}</p>
      <h3>What each answer does</h3>
      <table class="ff-dec-effects">
        <tbody>
          {wait.choices.map(c => (
            <tr key={c}>
              <th scope="row">{c}</th>
              <td>{does(c)}</td>
            </tr>
          ))}
        </tbody>
      </table>
      {wait.consumed.length > 0 && <h3>What it decides on</h3>}
      <Consumed runId={runId} wait={wait} />
    </AnswerBar>
  );
}
