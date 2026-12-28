# std: the standard library

The workflow content that ships with Feature Flow: the delivery process Feature
Factory proved, with the first design's review and merge improvements. It is
policy, not engine: any of it may be replaced (`docs/08` section 6).

Status: written 2026-11-01 against the design. Since build milestone M1
(2026-11-02), `ff validate library/std` loads every template and fragment with
no diagnostic, and the readable forms of the templates are golden files
in `tests/FeatureFlow.Validation.Tests/Golden/`. The formats the design left
open are LOG 62 to 65, approved 2026-11-01.

| Folder | Holds |
|---|---|
| `templates/` | `ticket_delivery`, `epic_delivery`, `project_delivery`: wrappers of the `*_flow` fragments (`docs/03` section 11.1); `quick_ticket`: a small ticket, without a plan |
| `fragments/` | `ticket_flow`, `epic_flow`, `project_flow` (each template's body, its roles, tasks and child template parameters with std's defaults), `baseline`, `plan_and_validate`, `standard_review`, `fix_loop`, `verify_and_review`, `merge_into_parent`, `plan_children`, `trace`, `deliver_in_order` |
| `tasks/` | One per agent step |
| `prompts/` | The reporting preamble every agent step gets; decision and pull request text |
| `skills/` | `verification`, `review`, `solution_design` |
| `roles/` | `planner`, `designer`, `implementer`, `fixer`, `reviewer`, `triager`, `conflict_resolver` |
| `artifact_types/` | Seven document types and seven engine-only evidence types |
| `decision_types/` | The gates std uses, and the engine-raised types by pattern |
| `status_map.yaml` | The abstract tracker statuses templates use |
| `tests/` | Workflow test files (`docs/09` section 4.3), one scenario each |

Since M2 (2026-11-02), `tests/` holds std's workflow test files (`docs/09`
section 4.3): for each template its main path, its correction loop, escalation
when attempts run out, and a lost merge race, and for `project_delivery`
partial delivery. `ff test library/std/tests` runs them without Temporal.

Not yet written: tracker or pull request skills, which depend on the toolsets
an organisation configures.
