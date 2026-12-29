"""Control runs for the M3 checks ("Verify, do not assert", CONTRIBUTING.md; tools/controls.py says what a control is).

The integration controls need a Temporal dev server (FF_TEMPORAL_ADDRESS, default localhost:7233).

Usage, from anywhere:  FF_TEMPORAL_ADDRESS=localhost:7833 python3 tools/check_m3_controls.py [name ...]
Takes about half an hour; the continue-as-new controls each wait for the scenario's three-minute deadline.
"""
from controls import main

APPROVAL = "src/FeatureFlow.Model/Approval.cs"
ANSWERS = "src/FeatureFlow.Interpreter/Answers.cs"
WORKFLOW = "src/FeatureFlow.Engine/RunWorkflow.cs"
CARRY = "src/FeatureFlow.Interpreter/Carry.cs"
CHECKS = "src/FeatureFlow.Validation/RunStartChecks.cs"
API_PROJECT = "src/FeatureFlow.Api/FeatureFlow.Api.csproj"
OVERRIDES = "src/FeatureFlow.Interpreter/RunOverrides.cs"

INTEGRATION = "tests/FeatureFlow.Integration.Tests"
SP1 = (INTEGRATION, "FullyQualifiedName~ContinueAsNewTests")
SP1_TEST = "Children_ending_and_answers_arriving_during_hand_overs_are_not_lost"

CONTROLS = [
    {
        "name": "n1: a child signals its parent's run id, not its workflow id (SP1 N1)",
        "edits": [(WORKFLOW, "await Workflow.GetExternalWorkflowHandle(workflowId).SignalAsync(signal, args);",
                   "await Workflow.GetExternalWorkflowHandle(workflowId, signal == RunWorkflowNames.ChildEnded ? Workflow.Info.Parent?.RunId : null).SignalAsync(signal, args);")],
        "tests": [SP1],
        "expect": [SP1_TEST],
    },
    {
        "name": "n2: children take the default parent-close policy, terminate (SP1 N2)",
        "edits": [(WORKFLOW, "ParentClosePolicy = ParentClosePolicy.Abandon,", "ParentClosePolicy = ParentClosePolicy.Terminate,")],
        "tests": [SP1],
        "expect": [SP1_TEST],
    },
    {
        "name": "no drain: the run continues-as-new with activities in flight",
        "edits": [(WORKFLOW, "if (draining && inFlightActivities == 0 && !await HandOverAsync())", "if (draining && !await HandOverAsync())"),
                  (WORKFLOW, "if (late.Count > 0 || recorded || !Workflow.AllHandlersFinished || inFlightActivities > 0)",
                   "if (late.Count > 0 || recorded || !Workflow.AllHandlersFinished)")],
        "tests": [SP1],
        "expect": [SP1_TEST],
    },
    {
        "name": "child ends that arrive while draining are not carried",
        "edits": [(WORKFLOW, "new ShellState(core.Snapshot(), pendingChildEnds.ToList(),",
                   "new ShellState(core.Snapshot(), new List<string>(),")],
        "tests": [SP1],
        "expect": [SP1_TEST],
    },
    {
        "name": "a non-retryable step activity failure is not caught",
        "edits": [(WORKFLOW, "catch (ActivityFailureException e)\n        {\n            // A non-retryable activity failure",
                   "catch (ActivityFailureException e) when (e.Message.Length < 0)\n        {\n            // A non-retryable activity failure")],
        "tests": [(INTEGRATION, "FullyQualifiedName~StepFailureTests")],
        "expect": ["A_non_retryable_activity_failure_fails_the_attempt_and_escalates"],
    },
    {
        "name": "attempt grants not held to the hard ceiling",
        "edits": [(OVERRIDES, "        if (over is null)\n            return null;\n",
                   "        if (over is null || !beyond)\n            return null;\n")],
        "tests": [("tests/FeatureFlow.Interpreter.Tests", None)],
        "expect": ["A_grant_above_the_hard_ceiling_needs_an_administrator(attempts: 2, administrator: False, accepted: False)",
                   "A_grant_that_raises_the_run_ceiling_above_its_hard_ceiling_needs_an_administrator"],
    },
    {
        "name": "the library's default_approval ignored",
        "edits": [(APPROVAL, "if (Declared(type, declared) is { } item)\n            return new(",
                   "if (Declared(type, declared) is { DefaultRoles.Count: > 999 } item)\n            return new(")],
        "tests": [("tests/FeatureFlow.Api.Tests", None)],
        "expect": ["Who_may_answer_is_the_organisation_rule_then_the_library_default_then_the_fallback"],
    },
    {
        "name": "a repeated answer is not recognised as a duplicate",
        "edits": [(ANSWERS, "return closed.Key == Key(a) ? new Duplicate()",
                   'return closed.Key == "" ? new Duplicate()')],
        "tests": [(INTEGRATION, "FullyQualifiedName~A_std_ticket_runs_to_completion_driven_through_the_cli")],
        "expect": ["A_std_ticket_runs_to_completion_driven_through_the_cli"],
    },
    {
        "name": "carried state drops the applied patches",
        "edits": [(CARRY, "s.Patches.Select(PatchReader.Write).ToList(),", "new List<string>(),")],
        "tests": [("tests/FeatureFlow.Interpreter.Tests", None)],
        "expect": ["A_run_carried_after_every_input_takes_the_same_path_as_one_that_is_not"],
    },
    {
        "name": "configured providers (check 21) removed",
        "edits": [(CHECKS, "            if (configured(need.Type, mapped?.Instance) ||", "            if (true || configured(need.Type, mapped?.Instance) ||")],
        "tests": [("tests/FeatureFlow.Validation.Tests", None), (INTEGRATION, "FullyQualifiedName~A_run_needing_a_provider")],
        "expect": ["Check_21_names_each_provider_type_that_is_not_configured", "A_run_needing_a_provider_that_is_not_configured_is_refused_at_start"],
    },
    {
        "name": "Api references Engine (docs/11 section 2.3)",
        "edits": [(API_PROJECT, "  <ItemGroup>\n    <ProjectReference", "  <ItemGroup>\n    <ProjectReference Include=\"..\\FeatureFlow.Engine\\FeatureFlow.Engine.csproj\" />\n    <ProjectReference")],
        "tests": [("tests/FeatureFlow.Architecture.Tests", None)],
        "expect": ["Every_project_under_src_and_hosts_obeys_the_reference_rules"],
    },
]


if __name__ == "__main__":
    main(CONTROLS)
