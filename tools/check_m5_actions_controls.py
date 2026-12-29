"""Control runs for the M5 engine actions and checks
("Verify, do not assert", CONTRIBUTING.md; tools/controls.py says what a control is).

The integration controls need a Temporal dev server (FF_TEMPORAL_ADDRESS, default localhost:7233). No control
needs Docker, a real model or GitHub: they run on the in-memory providers.

Usage, from anywhere:  FF_TEMPORAL_ADDRESS=localhost:8533 python3 tools/check_m5_actions_controls.py [name ...]
"""
from controls import main

PROVIDER_CALL = "src/FeatureFlow.Providers.Shared/ProviderCall.cs"
ERRORS = "src/FeatureFlow.Providers.Abstractions/Provider.cs"
RUNS = "src/FeatureFlow.Api/RunEndpoints.cs"
ROUTES = "src/FeatureFlow.Validation/RouteChecks.cs"
MODEL_ACTIONS = "src/FeatureFlow.Model/Actions.cs"
LOOKUP = "src/FeatureFlow.Interpreter/ArtifactLookup.cs"
SPECS = "src/FeatureFlow.Interpreter/StepSpecs.cs"
SCM = "src/FeatureFlow.Engine/Actions/SourceControl.cs"
WAITING = "src/FeatureFlow.Engine/Actions/Waiting.cs"
TESTING = "src/FeatureFlow.Engine/Actions/Testing.cs"
ACTIONS = "src/FeatureFlow.Engine/Actions/EngineActions.cs"
RESULTS = "src/FeatureFlow.Engine/Actions/ResultFiles.cs"
ACTIVITIES = "src/FeatureFlow.Engine/Activities.cs"
WORKFLOW = "src/FeatureFlow.Engine/RunWorkflow.cs"
RUN_START = "src/FeatureFlow.Validation/RunStartChecks.cs"
WORKSPACE = "src/FeatureFlow.Engine.Agent/StepWorkspace.cs"
PUBLISHING = "src/FeatureFlow.Engine.Agent/StepPublishing.cs"
JOINS = "src/FeatureFlow.Interpreter/Joins.cs"
ANSWERS = "src/FeatureFlow.Interpreter/Answers.cs"
GITHUB_API = "src/Providers/FeatureFlow.Providers.GitHub/GitHubApi.cs"
GITHUB_CI = "src/Providers/FeatureFlow.Providers.GitHub/GitHubActionsCi.cs"
GIT_VCS = "src/Providers/FeatureFlow.Providers.Git/GitVcs.cs"

ENGINE = "tests/FeatureFlow.Engine.Tests"
AGENT = "tests/FeatureFlow.Engine.Agent.Tests"
CORE_TESTS = "tests/FeatureFlow.Interpreter.Tests"
VALIDATION_TESTS = "tests/FeatureFlow.Validation.Tests"
INTEGRATION = "tests/FeatureFlow.Integration.Tests"
GITHUB_TESTS = ("tests/Providers/FeatureFlow.Providers.GitHub.Tests", "Category!=Live")
GIT_RETRY_TESTS = ("tests/Providers/FeatureFlow.Providers.Git.Tests", "FullyQualifiedName~GitCredentialRetryTests")


def it(name):
    """The integration tests whose name contains this text."""
    return (INTEGRATION, f"FullyQualifiedName~{name}")


CONTROLS = [
    {
        "name": "require_tested: a head with no passing test.run result is merged",
        "edits": [(SCM, 'if (run.Bool("require_tested", true))', 'if (run.Bool("require_tested", true) && false)')],
        "tests": [(ENGINE, None)],
        "expect": ["A_head_without_passing_test_evidence_is_not_merged"],
    },
    {
        "name": "require_checks: a head whose checks failed is merged",
        "edits": [(SCM, 'if (run.Bool("require_checks", true))', 'if (run.Bool("require_checks", true) && false)')],
        "tests": [(ENGINE, None)],
        "expect": ["A_head_with_failed_checks_is_not_merged_and_require_checks_false_lets_it_through"],
    },
    {
        "name": "F1 at merge time: the default branch is not re-read, so the engine merges where the organisation forbids",
        "edits": [(SCM, "if (target != defaultBranch ||",
                   "if (true || target != defaultBranch ||")],
        "tests": [(ENGINE, None)],
        "expect": ["F1_at_merge_time_asks_a_person_whose_approval_makes_the_engine_merge_into_the_default_branch"],
    },
    {
        "name": "check 23: run start lets a standalone ticket ask for an engine merge into the default branch",
        "edits": [(RUN_START, "if (engineCanMerge == false || RepositoryPatterns.Any(engineMayMerge, repository))",
                   "if (true || engineCanMerge == false || RepositoryPatterns.Any(engineMayMerge, repository))")],
        "tests": [(ENGINE, None), it("ForgeTicketTests.F1_")],
        "expect": ["F1_a_standalone_ticket_asking_for_an_engine_merge_into_the_default_branch_is_refused_at_run_start",
                   "F1_reads_the_default_branch_from_the_code_host_not_main",
                   "F1_through_the_engine_a_standalone_ticket_asking_for_an_engine_merge_into_the_default_branch_does_not_start"],
    },
    {
        "name": "check 24: an unprotected default branch is accepted",
        "edits": [(RUN_START, "        if (isProtected)\n",
                   "        if (isProtected || repository.Length > 0)\n")],
        "tests": [(ENGINE, None)],
        "expect": ["Check_24_an_unprotected_default_branch_is_refused_until_accepted_and_always_where_the_organisation_requires_protection"],
    },
    {
        "name": "ci.checks: a check the target branch requires that has not appeared is not waited for (LOG 147)",
        "edits": [(WAITING, 'pending.AddRange(required.Where(r => !Appeared(r)).Select(r => $"check {r}, which {target} requires, has not appeared"));', "")],
        "tests": [(ENGINE, None)],
        "expect": ["An_early_third_party_check_does_not_pass_while_a_check_the_base_requires_has_not_appeared"],
    },
    {
        "name": "ci.checks: with CI configured, the grace is not waited out (LOG 147)",
        "edits": [(WAITING, "if (hasCi && elapsed < grace)", "if (hasCi && elapsed < grace && false)")],
        "tests": [(ENGINE, None)],
        "expect": ["An_expected_check_name_is_waited_for_and_with_CI_configured_the_whole_grace_is_waited",
                   "Wait_condition_on_checks_waits_for_CI_to_report_when_it_is_configured"],
    },
    {
        "name": "ci.checks: the grace ends at the first check of any kind (review F1)",
        "edits": [(WAITING, "if (hasCi && elapsed < grace)", "if (hasCi && elapsed < grace && status.Checks.Count == 0)")],
        "tests": [(ENGINE, None)],
        "expect": ["An_expected_check_name_is_waited_for_and_with_CI_configured_the_whole_grace_is_waited"],
    },
    {
        "name": "wait.condition: checks are judged with no grace (review F2)",
        "edits": [(WAITING, "state.Base, state.HeadRevision, [], DefaultGrace, elapsed);", "state.Base, state.HeadRevision, [], TimeSpan.Zero, elapsed);")],
        "tests": [(ENGINE, None)],
        "expect": ["Wait_condition_on_checks_waits_for_CI_to_report_when_it_is_configured"],
    },
    {
        "name": "ci.checks: a head that changes while waiting is not noticed",
        "edits": [(WAITING, "if (waitedOn != head)", "if (waitedOn != head && false)")],
        "tests": [(ENGINE, None)],
        "expect": ["A_head_that_changes_while_checks_are_awaited_raises_an_intervention"],
    },
    {
        "name": "check 31: an action runs with inputs its contract does not allow",
        "edits": [(SPECS, "is { Count: > 0 } errors)",
                   "is { Count: > 999 } errors)")],
        "tests": [(CORE_TESTS, None)],
        "expect": [("An_engine_actions_inputs_outside_its_contract_at_step_start_stop_the_step_before_it_runs", 10), "A_run_child_step_whose_inputs_evaluate_outside_its_contract_cannot_start_its_child",
                   "A_plan_expand_step_whose_inputs_evaluate_outside_its_contract_cannot_start"],
    },
    {
        "name": "check 33: a tier tag the manifest does not declare is ignored",
        "edits": [(TESTING, "StepStartChecks.TierTags(repo.FullName, manifest, tags, d);", "_ = d;")],
        "tests": [(ENGINE, None)],
        "expect": ["Check_33_a_tag_that_matches_no_tier_raises_an_intervention_and_no_manifest_does_too"],
    },
    {
        "name": "check 32: a step starts with a consumed artifact no step produced",
        "edits": [(SPECS, "if (atStart && lookup.MissingConsumed(stepId) is { } missing)",
                   "if (atStart && false && lookup.MissingConsumed(stepId) is { } missing)")],
        "tests": [it("StepStartCheckTests")],
        "expect": ["Check_32_a_step_whose_consumed_artifact_was_never_produced_raises_an_intervention"],
    },
    {
        "name": "test.run: an earlier result is adopted for a different head",
        "edits": [(TESTING, "earlier.Repository == repo.FullName && earlier.Revision == head && !earlier.Baseline",
                   "earlier.Repository == repo.FullName && !earlier.Baseline")],
        "tests": [(ENGINE, None)],
        "expect": ["A_head_already_tested_with_the_same_tiers_adopts_the_result_and_runs_nothing"],
    },
    {
        "name": "TRX: failed tests are counted as passed",
        "edits": [(RESULTS, 'case "Passed":', 'case "Passed" or "Failed":')],
        "tests": [(ENGINE, None)],
        "expect": ["TRX_counts_outcomes_and_keeps_each_failures_first_line", "Failed_tests_are_failed_and_a_baseline_that_is_not_clean_is_baseline_failed"],
    },
    {
        "name": "analysis.run: the baseline is ignored, so old issues fail the run",
        "edits": [(TESTING, "var fresh = counted.Where(i => !known.Contains(i.Fingerprint)).ToList();", "var fresh = counted.ToList();")],
        "tests": [(ENGINE, None)],
        "expect": ["Analysis_fails_on_new_issues_against_the_baseline_and_not_on_old_ones"],
    },
    {
        "name": "clean_up: the work branch is not reset",
        "edits": [(ACTIONS, 'Must(await vcs.PushAsync(repo, reference, start, null, current, ct), "reset the work branch");', "")],
        "tests": [(ENGINE, None)],
        "expect": ["A_clean_up_resets_the_work_branch_to_where_the_step_started_and_keeps_what_it_removes"],
    },
    {
        "name": "clean_up: a later step's hidden reference keeps the discarded commits",
        "edits": [(ACTIONS, "foreach (var step in stepIds)", "foreach (var step in stepIds.Take(0))")],
        "tests": [(ENGINE, None)],
        "expect": ["A_clean_up_resets_the_work_branch_to_where_the_step_started_and_keeps_what_it_removes"],
    },
    {
        "name": "actions: the parent branch is main, not the code host's default branch",
        "edits": [(ACTIONS, 'parentBranches[repo.FullName] = branch = Must(await CodeHost.GetDefaultBranchAsync(repo, ct), "read the default branch");',
                   'parentBranches[repo.FullName] = branch = "main";')],
        "tests": [(ENGINE, None)],
        "expect": ["A_pull_request_is_opened_into_the_default_branch_read_from_the_code_host_and_adopted_on_a_rerun"],
    },
    {
        "name": "agent step: the parent branch is main, not the code host's default branch (M4 follow-up 3)",
        "edits": [(WORKSPACE, "spec.ParentBranches.GetValueOrDefault(repo.FullName) ?? await DefaultBranchAsync();",
                   'spec.ParentBranches.GetValueOrDefault(repo.FullName) ?? "main";')],
        "tests": [(AGENT, None)],
        "expect": ["The_parent_branch_is_the_default_branch_the_code_host_names"],
    },
    {
        "name": "agent step: the manifest's setup commands are not run (M4 follow-up 1)",
        "edits": [(WORKSPACE, 'await step.ManifestCommandsAsync(sandbox, manifest?.Setup ?? [], "setup");', "")],
        "tests": [(AGENT, None)],
        "expect": ["Setup_runs_before_the_agent_and_after_changes_runs_after_it_committed_and_is_committed_with_the_step",
                   "A_failing_setup_command_fails_the_attempt_before_the_agent_starts"],
    },
    {
        "name": "agent step: after_changes is not run (M4 follow-up 1)",
        "edits": [(PUBLISHING, "if (step.Writes && head != startRevision && checkout.Manifest is { AfterChanges.Count: > 0 } manifest)",
                   "if (step.Writes && head.Length < 0 && checkout.Manifest is { AfterChanges.Count: > 0 } manifest)")],
        "tests": [(AGENT, None)],
        "expect": ["Setup_runs_before_the_agent_and_after_changes_runs_after_it_committed_and_is_committed_with_the_step"],
    },
    {
        "name": "LOG 137: a start's parent branch is dropped, so the run works on and merges into the default branch",
        "edits": [(RUNS, "HandOverEvents: handOver, ParentBranch: parentBranch,",
                   "HandOverEvents: handOver,")],
        "tests": [it("A_ticket_started_with_a_parent_branch")],
        "expect": ["A_ticket_started_with_a_parent_branch_lands_there_by_an_engine_merge_and_main_is_untouched"],
    },
    {
        "name": "LOG 137: any named parent branch skips F1, even the default branch",
        "edits": [(ACTIVITIES, "targets.Where(n => defaults.TryGetValue(n, out var branch) && (start.ParentBranch ?? branch) == branch)",
                   "targets.Where(n => defaults.ContainsKey(n) && start.ParentBranch is null)")],
        "tests": [(ENGINE, None)],
        "expect": ["F1_still_applies_when_a_start_names_the_default_branch_as_the_parent_branch"],
    },
    # Added for the review of PR 6 (docs/build/m5-results.md).
    {
        "name": "review 1: merge evidence is found by its type's name alone",
        "edits": [(ACTIONS, "scope.Artifacts.Where(a => a.Evidence && a.Action is { } action && producers.Contains(action) && TypeName(a.Type) == type)",
                   "scope.Artifacts.Where(a => TypeName(a.Type) == type)")],
        "tests": [(ENGINE, None)],
        "expect": [("Evidence_that_no_testing_action_produced_is_not_merged", 3), "Test_integration_results_do_not_satisfy_require_tested"],
    },
    {
        "name": "review 1: the workflow marks no artifact as evidence, so nothing can merge",
        "edits": [(LOOKUP, "public bool IsEvidence(ItemRef? type) => ",
                   "public bool IsEvidence(ItemRef? type) => type is null && ")],
        "tests": [it("A_std_ticket_runs_on_the_memory_providers")],
        "expect": ["A_std_ticket_runs_on_the_memory_providers_to_an_engine_merge_into_its_parent_branch"],
    },
    {
        "name": "review 8 B1: merge evidence for another repository counts",
        "edits": [(SCM, '"test_results", "test.run")).Where(t => t.Value.Repository == repo.FullName).ToList();',
                   '"test_results", "test.run")).ToList();')],
        "tests": [(ENGINE, None)],
        "expect": ["Evidence_for_another_repository_at_the_same_revision_is_not_merged"],
    },
    {
        "name": "review 2: TRX outcomes other than Passed count as skipped",
        "edits": [(RESULTS, 'case "NotExecuted":', 'case "NotExecuted" or "PassedButRunAborted" or "NotRunnable" or "Inconclusive" or "Timeout":')],
        "tests": [(ENGINE, None)],
        "expect": [("A_TRX_outcome_other_than_passed_or_not_executed_fails", 4)],
    },
    {
        "name": "review 2: a TRX run's own outcome is ignored",
        "edits": [(RESULTS, "if (run is not null and not", "if (false && run is not null and not")],
        "tests": [(ENGINE, None)],
        "expect": ["A_TRX_run_that_aborted_fails_even_when_every_result_passed"],
    },
    {
        "name": "review 2: JUnit suite-level errors and counts are ignored",
        "edits": [(RESULTS, 'foreach (var suite in root.DescendantsAndSelf().Where(e => e.Name.LocalName == "testsuite"))',
                   'foreach (var suite in root.DescendantsAndSelf().Where(e => e.Name.LocalName == "never"))')],
        "tests": [(ENGINE, None)],
        "expect": ["A_JUnit_suite_level_error_or_unattributed_failure_count_fails"],
    },
    {
        "name": "review 2: a tier that ran no tests passes",
        "edits": [(TESTING, "results.Passed == 0 && results.Failed == 0\n", "results.Passed < 0 && results.Failed == 0\n")],
        "tests": [(ENGINE, None)],
        "expect": [("A_tier_that_ran_no_tests_is_not_a_pass", 2)],
    },
    {
        "name": "review 3: a SARIF entry of the wrong kind escapes as a non-format error",
        "edits": [(RESULTS, "catch (Exception e) when (e is InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException)",
                   "catch (Exception e) when (e is KeyNotFoundException)")],
        "tests": [(ENGINE, None)],
        "expect": [("A_SARIF_file_without_runs_does_not_parse", 4)],
    },
    {
        "name": "review 3: an unexpected exception in an action escapes, so Temporal retries it for ever",
        "edits": [(ACTIONS, "catch (Exception e) when (e is not (ActionInfrastructureException or OperationCanceledException))",
                   "catch (Exception e) when (e is ArithmeticException)")],
        "tests": [(ENGINE, None)],
        "expect": ["An_unexpected_exception_in_an_action_raises_an_intervention_rather_than_a_retry"],
    },
    {
        "name": "review 4: only a failure conclusion fails (the old deny-list, narrowed)",
        "edits": [(WAITING, "return list.Where(c => !Passing.Contains(c.Conclusion!))", "return list.Where(c => c.Conclusion == Conclusions.Failure)")],
        "tests": [(ENGINE, None)],
        "expect": [("Only_success_neutral_and_skipped_pass", 5)],
    },
    {
        "name": "review 4: an unknown conclusion is judged instead of raising an intervention",
        "edits": [(WAITING, "if (list.FirstOrDefault(c => !Passing.Contains", "if (false && list.FirstOrDefault(c => !Passing.Contains")],
        "tests": [(ENGINE, None)],
        "expect": ["A_conclusion_the_engine_does_not_know_raises_an_intervention"],
    },
    {
        "name": "review 5: a poll interval of any length passes check 31",
        "edits": [(MODEL_ACTIONS, "Durations.Parse(d) < minimum)",
                   "Durations.Parse(d) < TimeSpan.Zero)")],
        "tests": [(CORE_TESTS, None)],
        "expect": [("An_engine_actions_inputs_outside_its_contract_at_step_start_stop_the_step_before_it_runs(action: \"ci.checks\"", 2), "An_engine_actions_inputs_outside_its_contract_at_step_start_stop_the_step_before_it_runs(action: \"wait.condition\""],
    },
    {
        "name": "review 9: a clean_up work error is thrown, to be retried for ever",
        "edits": [(ACTIONS, "        catch (ActionStop stop)\n        {\n            // The resets made before the stop are still reported.",
                   "        catch (ActionStop stop) when (stop.Kind == \"never\")\n        {\n            // The resets made before the stop are still reported.")],
        "tests": [(ENGINE, None)],
        "expect": ["A_clean_up_whose_push_is_refused_returns_the_error_and_moves_nothing"],
    },
    {
        "name": "review 8 B3: clean_up resets to where the first execution started, not the latest",
        "edits": [(ACTIONS, "for (var n = executions; n >= 1 && starts.Count == 0; n--)", "for (var n = 1; n <= executions && starts.Count == 0; n++)")],
        "tests": [(ENGINE, None)],
        "expect": ["A_clean_up_resets_to_where_the_latest_execution_of_the_step_started"],
    },
    {
        "name": "review 10: tier commands and result paths come from the agent-written head",
        "edits": [(TESTING, "return await run.ManifestAsync(repo, at)",
                   "return await run.ManifestAsync(repo, run.WorkReference)")],
        "tests": [(ENGINE, None)],
        "expect": ["Tier_commands_and_result_paths_come_from_the_parent_branchs_manifest_not_the_heads"],
    },
    {
        "name": "review 10: a result file already in the checkout is read as this run's",
        "edits": [(TESTING, "if ((await ReadFilesAsync(path)).Count > 0)", "if (false)")],
        "tests": [(ENGINE, None)],
        "expect": ["A_result_file_already_in_the_checkout_that_cannot_be_removed_raises_an_intervention"],
    },
    {
        "name": "review 11: run start accepts a work branch that is the default or parent branch",
        "edits": [(ACTIVITIES, "if (work == defaultBranch || work == start.ParentBranch)", "if (work == \"never a branch\")")],
        "tests": [(ENGINE, None)],
        "expect": ["A_work_branch_that_is_the_default_or_parent_branch_is_refused_at_run_start"],
    },
    {
        "name": "review 8: the workflow never runs a clean_up reset",
        "edits": [(WORKFLOW, "case CleanUp c:",
                   'case CleanUp c when c.StepId == "never a step":')],
        "tests": [it("A_rejected_specification_resets_the_work_branch_to_where_planning_started")],
        "expect": ["A_rejected_specification_resets_the_work_branch_to_where_planning_started"],
    },
    {
        "name": "review 9: a refused clean_up is ignored and the step runs on the branch that was not reset",
        "edits": [(WORKFLOW, "if (!cleanUpFailures.Remove(stepId, out var error))",
                   "if (!cleanUpFailures.Remove(stepId, out var error) || error.Length > 0)")],
        "tests": [it("A_clean_up_the_remote_refuses")],
        "expect": ["A_clean_up_the_remote_refuses_raises_an_intervention_at_the_step_it_was_for"],
    },
    {
        "name": "review 13: an engine action is scheduled with no heartbeat timeout",
        "edits": [(WORKFLOW, "HeartbeatTimeout = TimeSpan.FromMinutes(2),",
                   "HeartbeatTimeout = null,")],
        "tests": [it("Every_action_has_a_heartbeat_timeout")],
        "expect": ["Every_action_has_a_heartbeat_timeout"],
    },
    # Added for the re-check of PR 6.
    {
        "name": "re-check R1: a network fault a provider lets escape stops the step for a person",
        "edits": [(ACTIONS, "catch (Exception e) when (e is HttpRequestException or IOException or System.Net.Sockets.SocketException or TimeoutException)",
                   "catch (Exception e) when (e is ArithmeticException)")],
        "tests": [(ENGINE, None)],
        "expect": [("A_network_fault_a_provider_lets_escape_is_retried_as_infrastructure", 4)],
    },
    {
        "name": "re-check R3: a clean_up aimed at a container is lost",
        "edits": [(JOINS, "run.State.Pending.Add(new Entry(branch.Steps[0].Id, cleanUpFirst));", "run.State.Pending.Add(new Entry(branch.Steps[0].Id, false));")],
        "tests": [(CORE_TESTS, None)],
        "expect": ["A_clean_up_aimed_at_a_container_is_the_clean_up_of_its_first_step"],
    },
    {
        "name": "re-check R3: a clean_up route aimed at a decision loads",
        "edits": [(ROUTES, "is { Form: StepForm.Decision })",
                   'is { Id: "never a step" })')],
        "tests": [(VALIDATION_TESTS, None)],
        "expect": ["Mutation_triggers_its_check_and_no_other(name: \"clean_up_to_a_decision\")"],
    },
    {
        "name": "re-check R3: a person may go to a decision with clean_up",
        "edits": [(ANSWERS, "return action.CleanUp && run.StepById(target)?.Form == StepForm.Decision", 'return action.CleanUp && run.StepById(target)?.Id == "never a step"')],
        "tests": [(CORE_TESTS, None)],
        "expect": ["A_person_may_not_go_to_a_decision_with_clean_up"],
    },
    {
        "name": "run start's warnings never reach the timeline",
        "edits": [(WORKFLOW, "if (prepared.Warnings.Count > 0)",
                   "if (prepared.Warnings.Count > 999)")],
        "tests": [it("Run_start_warnings_reach_the_timeline")],
        "expect": ["Run_start_warnings_reach_the_timeline"],
    },
    # Added for the engine-level SP4 (LOG 117's follow-up).
    {
        "name": "engine SP4: scm.merge reads no evidence, so an untested head lands in the race",
        "edits": [(SCM, "MissingEvidenceAsync(ActionRun run, RepoRef repo, string head)\n    {\n",
                   "MissingEvidenceAsync(ActionRun run, RepoRef repo, string head)\n    {\n        if (head.Length > 0)\n            return [];\n")],
        "tests": [it("EngineMergeRaceTests")],
        "expect": ["N2_a_merge_after_a_changing_catch_up_without_a_re_test_is_refused_by_the_engine"],
    },
    {
        "name": "engine SP4: scm.merge reports a refused merge as merged",
        "edits": [(SCM, '                return run.Report("base_moved");', '                return await RecordAsync(run, repo, target, method, head, targetRevision, targetRevision, EngineActor, false, pr);')],
        "tests": [it("EngineMergeRaceTests")],
        "expect": ["S1_three_tickets_forced_to_collide_all_merge_through_the_engine_and_none_is_lost"],
    },
    # Added for LOG 147 (the simplification after M5).
    {
        "name": "LOG 147: a CI tier's run is not recorded, so a retried activity triggers another",
        "edits": [(TESTING, 'run.RememberEventAsync($"ci_run {repo.FullName} {tier.Name} {head}"',
                   'run.RememberEventAsync($"ci_run {Guid.NewGuid()}"')],
        "tests": [(ENGINE, None)],
        "expect": ["A_retried_CI_tier_polls_the_run_it_recorded_and_triggers_no_second"],
    },
    {
        "name": "configuration faults: an action, run start and the agent step retry a refused credential for ever (LOG 147)",
        "edits": [(ERRORS, "IsConfigurationFault ? (StepOutcome.CannotAnswer, DescribeFault())",
                   'Reason == "control" ? (StepOutcome.CannotAnswer, DescribeFault())')],
        "tests": [(ENGINE, None), (AGENT, None)],
        "expect": [("A_refused_credential_stops_the_step_for_a_person_at_once", 2), "A_clean_up_whose_credential_is_refused_stops_for_a_person",
                   ("A_refused_credential_at_run_start_refuses_the_start_naming_the_configuration_fault", 2),
                   ("A_refused_credential_stops_the_agent_step_for_a_person", 2)],
    },
    {
        "name": "configuration faults: a stopped clean_up drops the resets already made",
        "edits": [(ACTIONS, "return new CleanUpResult(events, stop.Message);", "return new CleanUpResult([], stop.Message);")],
        "tests": [(ENGINE, None)],
        "expect": ["A_clean_up_refused_in_a_later_repository_still_reports_the_resets_it_made_before"],
    },
    {
        "name": "configuration faults: GitHub requests and git operations are not retried with a fresh credential (LOG 147)",
        "edits": [(PROVIDER_CALL, "catch (ProviderException e) when (e.Error.IsConfigurationFault)",
                   'catch (ProviderException e) when (e.Error.Reason == "control")')],
        "tests": [GITHUB_TESTS, GIT_RETRY_TESTS],
        "expect": [("A_refused_credential_is_retried_once_with_a_fresh_token", 4), ("A_refused_operation_runs_once_more_with_a_fresh_credential", 3)],
    },
    {
        "name": "configuration faults: the retry reuses the cached token (LOG 147)",
        "edits": [(GITHUB_API, "if (!fresh && tokens.TryGetValue(cacheKey, out var cached)", "if (tokens.TryGetValue(cacheKey, out var cached)")],
        "tests": [GITHUB_TESTS],
        "expect": [("A_refused_credential_is_retried_once_with_a_fresh_token", 4)],
    },
    {
        "name": "CI downloads: a result file decompresses without the cap (review F4)",
        "edits": [(GITHUB_CI, "CopyCappedAsync(source, reader, MaxDownloadBytes, cancellationToken)", "CopyCappedAsync(source, reader, long.MaxValue, cancellationToken)")],
        "tests": [GITHUB_TESTS],
        "expect": ["A_result_file_that_decompresses_past_the_cap_refuses_the_read"],
    },
    {
        "name": "configuration faults: the GitHub client retries without waiting (review F5)",
        "edits": [(PROVIDER_CALL, "        await Task.Delay(delay, cancellationToken);\n",
                   "")],
        "tests": [GITHUB_TESTS],
        "expect": [("A_refused_credential_is_retried_once_with_a_fresh_token", 4)],
    },
    {
        "name": "configuration faults: git's retry reuses the cached credential (review F5)",
        "edits": [(GIT_VCS, "if (fresh || !credentials.TryGetValue(cacheKey, out var credential)", "if (!credentials.TryGetValue(cacheKey, out var credential)")],
        "tests": [GIT_RETRY_TESTS],
        "expect": ["A_fresh_environment_issues_a_new_credential_and_a_normal_one_reuses_the_cache"],
    },
]


if __name__ == "__main__":
    main(CONTROLS)
