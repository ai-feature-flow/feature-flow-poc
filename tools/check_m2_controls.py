"""Control runs for the M2 checks ("Verify, do not assert", CONTRIBUTING.md; tools/controls.py says what a control is).

Usage, from anywhere:  python3 tools/check_m2_controls.py [name ...]
Takes a few minutes.
"""
from controls import main

CORE = "src/FeatureFlow.Interpreter/RunCore.cs"
JOINS = "src/FeatureFlow.Interpreter/Joins.cs"
VALUES = "src/FeatureFlow.Interpreter/Values.cs"
REDRIVE = "src/FeatureFlow.Testing.Workflows/FeatureFlow.Testing.Workflows.csproj"

CONTROLS = [
    {
        "name": "allowance check removed (F4)",
        "edits": [(CORE, "if (record.AttemptsUsed >= allowance)",
                   "if (false && record.AttemptsUsed >= allowance)")],
        "tests": ["tests/FeatureFlow.Testing.Workflows.Tests", "tests/FeatureFlow.Interpreter.Tests"],
        "expect": ['Std_workflow_test_passes(name: "ticket_fix_exhausted")', 'Std_workflow_test_passes(name: "epic_fix_exhausted")',
                   'Std_workflow_test_passes(name: "project_plan_exhausted")',
                   "Every_entry_counts_against_the_allowance_and_the_entry_after_the_last_is_refused"],
    },
    {
        "name": "routing without progress not detected (review B1)",
        "edits": [(CORE, "if (!enteredWithoutProgress.Add(step.Id))", "if (false && !enteredWithoutProgress.Add(step.Id))")],
        "tests": ["tests/FeatureFlow.Interpreter.Tests"],
        "expect": ["An_exhausted_step_routed_back_into_itself_escalates_instead_of_looping",
                   "Reaching_the_run_ceiling_in_a_self_loop_escalates_instead_of_looping"],
    },
    {
        "name": "race allowance removed (LOG 61)",
        "edits": [(CORE, "if (CountsRaces(step) && record.RacesUsed >= races)",
                   "if (CountsRaces(step) && false && record.RacesUsed >= races)")],
        "tests": ["tests/FeatureFlow.Testing.Workflows.Tests"],
        "expect": ['Std_workflow_test_passes(name: "ticket_races_exhausted")'],
    },
    {
        "name": "end-route rule removed (F9): a run with nothing left reports completed",
        "edits": [(CORE, "End(RunStatus.Incomplete, \"\", \"nothing is ready", "End(RunStatus.Completed, \"\", \"nothing is ready")],
        "tests": ["tests/FeatureFlow.Interpreter.Tests", "tests/FeatureFlow.Testing.Workflows.Tests"],
        "expect": ["An_unrouted_failure_ends_the_run_incomplete_not_completed"],
    },
    {
        "name": "re-entry keeps the current execution (DR12)",
        "edits": [(CORE, "            record.MoveAside();\n            record.Executions++;\n            record.Current = new Execution { Number = record.Executions };\n            if (!CountsRaces(step))",
                   "            record.Executions++;\n            record.Current ??= new Execution { Number = record.Executions };\n            if (!CountsRaces(step))")],
        "tests": ["tests/FeatureFlow.Interpreter.Tests", "tests/FeatureFlow.Testing.Workflows.Tests"],
        "expect": ["Reentry_clears_the_current_execution_and_keeps_the_previous_readable",
                   'Std_workflow_test_passes(name: "ticket_stale_output")'],
    },
    {
        "name": "a chain goes on after an item fails",
        "edits": [(JOINS, "            if (cls != OutcomeClass.Success)\n                return Join(container, state, \"any_failed\");",
                   "            if (cls == (OutcomeClass)99)\n                return Join(container, state, \"any_failed\");"),
                  (JOINS, "if (step.Form == StepForm.Chain && state.Branches.Take(i).Any(b => b != BranchStatus.Succeeded))",
                   "if (false && state.Branches.Take(i).Any(b => b != BranchStatus.Succeeded))")],
        "tests": ["tests/FeatureFlow.Testing.Workflows.Tests", "tests/FeatureFlow.Interpreter.Tests"],
        "expect": ['Std_workflow_test_passes(name: "project_partial_delivery")'],
    },
    {
        "name": "join all ignores a failed branch",
        "edits": [(JOINS, "Join(container, state, succeeded == state.Branches.Count ? \"completed\" : \"any_failed\")",
                   "Join(container, state, \"completed\")")],
        "tests": ["tests/FeatureFlow.Testing.Workflows.Tests"],
        "expect": ['Std_workflow_test_passes(name: "epic_child_failed")'],
    },
    {
        "name": "no CleanUp command emitted",
        "edits": [(CORE, "        run.Outbox.Add(new CleanUp(step.Id));\n", "")],
        "tests": ["tests/FeatureFlow.Testing.Workflows.Tests"],
        "expect": ['Std_workflow_test_passes(name: "ticket_spec_rejected")'],
    },
    {
        "name": "number outputs not converted to whole numbers (LOG 76)",
        "edits": [(VALUES, "    public static (object? Value, string? Error) Convert(object? value, string? type)\n    {\n",
                   "    public static (object? Value, string? Error) Convert(object? value, string? type)\n    {\n        if (type is \"number\" or null) return (value, null);\n")],
        "tests": ["tests/FeatureFlow.Interpreter.Tests"],
        "expect": ["A_loop_guard_reads_the_new_execution_and_a_number_given_as_a_double_evaluates_as_checked",
                   "An_undeclared_output_and_a_fractional_number_are_refused"],
    },
    {
        "name": "Temporalio referenced from the re-drive runner (LOG 66)",
        "edits": [(REDRIVE, "  <ItemGroup>\n", "  <ItemGroup>\n    <PackageReference Include=\"Temporalio\" />\n")],
        "tests": ["tests/FeatureFlow.Architecture.Tests"],
        "expect": ["Every_project_under_src_and_hosts_obeys_the_reference_rules"],
    },
]


if __name__ == "__main__":
    main(CONTROLS)
