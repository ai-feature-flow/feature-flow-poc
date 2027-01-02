"""Control runs for the M4 checks ("Verify, do not assert", CONTRIBUTING.md; tools/controls.py says what a control is).

The integration controls need a Temporal dev server (FF_TEMPORAL_ADDRESS, default localhost:7233) and Docker; they
build the sandbox image and publish the sandbox client on first use. No control calls a real model or GitHub.

Usage, from anywhere:  FF_TEMPORAL_ADDRESS=localhost:8033 python3 tools/check_m4_controls.py [name ...]
Takes about forty minutes.
"""
from controls import main

SHELL = "src/FeatureFlow.Providers.Shared/ShellSandbox.cs"
CLIENT = "src/FeatureFlow.SandboxClient/EngineClient.cs"
MCP = "src/FeatureFlow.SandboxClient/McpServer.cs"
HOOK = "src/FeatureFlow.SandboxClient/HookCommand.cs"
ENDPOINT = "src/FeatureFlow.Engine.Agent/AgentEndpoint.cs"
PROXY = "src/FeatureFlow.Engine.Agent/ModelProxy.cs"
TOKENS = "src/FeatureFlow.Engine.Agent/StepTokens.cs"
ACTIVITY = "src/FeatureFlow.Engine.Agent/AgentActivities.cs"
WORKSPACE = "src/FeatureFlow.Engine.Agent/StepWorkspace.cs"
SESSION = "src/FeatureFlow.Engine.Agent/StepSession.cs"
PUBLISHING = "src/FeatureFlow.Engine.Agent/StepPublishing.cs"
WORKFLOW = "src/FeatureFlow.Engine/RunWorkflow.cs"
RUNTIME = "src/Providers/FeatureFlow.Providers.ClaudeCode/ClaudeCodeRuntime.cs"
RUNTIMES = "src/FeatureFlow.Providers.Shared/AgentRuntimes.cs"
BROKER = "src/Providers/FeatureFlow.Providers.GitHub/AppCredentialBroker.cs"

INTEGRATION = "tests/FeatureFlow.Integration.Tests"
AGENT = "tests/FeatureFlow.Engine.Agent.Tests"
CLIENT_TESTS = "tests/FeatureFlow.SandboxClient.Tests"
RUNTIME_TESTS = "tests/Providers/FeatureFlow.Providers.ClaudeCode.Tests"
BROKER_TESTS = "tests/Providers/FeatureFlow.Providers.GitHub.Tests"


def it(name):
    """The integration tests whose name contains this text."""
    return (INTEGRATION, f"FullyQualifiedName~{name}")


CONTROLS = [
    {
        "name": "sp2-n1a: the sandbox client gives up at the first connection error instead of moving to another replica",
        "edits": [(CLIENT, "if (DateTimeOffset.UtcNow - failingSince > Budget)", "if (DateTimeOffset.UtcNow >= failingSince)")],
        "tests": [(CLIENT_TESTS, None), it("A_question_is_answered_after_the_agent_worker_is_restarted")],
        "expect": ["A_question_keeps_its_id_across_replicas_and_returns_the_answer", "The_hook_command_reaches_a_replica_that_comes_back_within_the_hold",
                   "A_question_is_answered_after_the_agent_worker_is_restarted"],
    },
    {
        "name": "sp2-n1b: an unreachable engine is returned to the agent as a tool error (LOG 60)",
        "edits": [(MCP, "            SessionStop.Mark(e.Message);\n            (onUnreachable ?? SessionStop.EndRuntime)();\n            return;",
                   "            text = \"engine unreachable: \" + e.Message + (onUnreachable is null ? \"\" : \"\");")],
        "tests": [(CLIENT_TESTS, None)],
        "expect": ["An_engine_unreachable_past_the_budget_ends_the_session_and_gives_the_agent_no_error"],
    },
    {
        "name": "sp2-n2: the hook command fails closed: an unreachable engine is a denial (R19)",
        "edits": [(HOOK, "            SessionStop.Mark(e.Message);\n", "            SessionStop.Mark(e.Message);\n            if (e.Message.Length > 0)\n                return 2;\n")],
        "tests": [(CLIENT_TESTS, None)],
        "expect": ["The_hook_command_holds_while_no_replica_answers_and_then_applies_the_runtime_s_unreachable_reply"],
    },
    {
        "name": "LOG 59: a question is not opened idempotently by its id",
        "edits": [(ENDPOINT, "        if (existing is not null)\n            return existing.StepKey", "        if (existing is not null && existing.Status == \"control\")\n            return existing.StepKey")],
        "tests": [(AGENT, None)],
        "expect": ["A_question_opened_twice_with_one_id_is_one_question_signalled_once"],
    },
    {
        "name": "no correction turns: the first rejected report fails the attempt",
        "edits": [(ENDPOINT, "        if (rejected > step.Limits.CorrectionTurns)",
                   "        if (rejected > 0)"),
                  (ENDPOINT, "        return rejected + 1 > step.Limits.CorrectionTurns",
                   "        return rejected + 1 > 0")],
        "tests": [(AGENT, None), it("A_rejected_report_is_corrected_within_the_correction_turns")],
        "expect": ["Two_rejected_reports_get_correction_turns_and_a_third_fails_the_attempt", "A_corrected_report_is_accepted",
                   "A_rejected_report_is_corrected_within_the_correction_turns"],
    },
    {
        "name": "sp5-n2: the model proxy forwards the step's token instead of the credential",
        "edits": [(PROXY, "        var credential = await options.Credential(cancellationToken);",
                   "        var credential = context.Request.Headers.Authorization.ToString().Replace(\"Bearer \", \"\", StringComparison.Ordinal);")],
        "tests": [(AGENT, None), it("An_implementer_step_commits_to_the_hidden_reference_then_the_work_branch")],
        "expect": ["The_model_proxy_replaces_the_step_token_with_the_credential", "An_implementer_step_commits_to_the_hidden_reference_then_the_work_branch"],
    },
    {
        "name": "F6: the worker's model credential is passed into the sandbox's environment",
        "edits": [(RUNTIMES, "            [\"HOME\"] = paths.Home,",
                   "            [\"HOME\"] = paths.Home,\n            [\"CLAUDE_CODE_OAUTH_TOKEN\"] = System.Environment.GetEnvironmentVariable(\"CLAUDE_CODE_OAUTH_TOKEN\") ?? \"absent\",")],
        "tests": [(RUNTIME_TESTS, None), it("The_sandbox_holds_no_model_credential")],
        "expect": ["The_cli_runs_in_the_checkout_with_the_step_token_and_no_credential_and_reads_the_task_from_a_file", "The_sandbox_holds_no_model_credential_in_its_environment_home_or_transcript"],
    },
    {
        "name": "DR19: the runtime's home is the image's, not the engine's",
        "edits": [(RUNTIMES, "            [\"HOME\"] = paths.Home,", "            [\"HOME\"] = \"/home/node\",")],
        "tests": [(RUNTIME_TESTS, None), it("The_sandbox_holds_no_model_credential")],
        "expect": ["The_cli_runs_in_the_checkout_with_the_step_token_and_no_credential_and_reads_the_task_from_a_file", "The_sandbox_holds_no_model_credential_in_its_environment_home_or_transcript"],
    },
    {
        "name": "DR17: the output folder is not created before the agent starts",
        "edits": [(WORKSPACE, "[paths.Checkout, paths.Output, \"/ff/inputs\", \"/ff/state\", \"/ff/tmp\"]", "[paths.Checkout, \"/ff/inputs\", \"/ff/state\", \"/ff/tmp\"]")],
        "tests": [it("The_output_folder_is_the_agent_s_and_empty")],
        "expect": ["The_output_folder_is_the_agent_s_and_empty_before_it_starts"],
    },
    {
        "name": "DR16: the runtime's MCP tool timeout is shorter than the question timeout",
        "edits": [(RUNTIMES, "(limits.QuestionsTimeout ?? AgentStepLimits.DefaultQuestionsTimeout)\n        + TimeSpan.FromMinutes(15);",
                   "TimeSpan.FromMinutes(1);")],
        "tests": [(RUNTIME_TESTS, None)],
        "expect": ["The_settings_are_written_read_only_and_call_the_sandbox_client_for_every_hook"],
    },
    {
        "name": "no commit detection: commits are pushed only when the session has ended",
        "edits": [(SESSION, "if (DateTimeOffset.UtcNow >= nextPush)", "if (DateTimeOffset.UtcNow < DateTimeOffset.MinValue.AddYears(1))")],
        "tests": [it("An_implementer_step_commits_to_the_hidden_reference_then_the_work_branch")],
        "expect": ["An_implementer_step_commits_to_the_hidden_reference_then_the_work_branch"],
    },
    {
        "name": "pushes go to the work branch, not the hidden reference",
        "edits": [(WORKSPACE, "Must(await vcs.PushAsync(repo, hiddenRef, bundle.Head, bundle, hiddenRevision, ct), \"push to the hidden reference\");",
                   "Must(await vcs.PushAsync(repo, $\"refs/heads/{workBranch}\", bundle.Head, bundle, lastPushed, ct), \"push to the hidden reference\");")],
        "tests": [it("An_implementer_step_commits_to_the_hidden_reference_then_the_work_branch")],
        "expect": ["An_implementer_step_commits_to_the_hidden_reference_then_the_work_branch"],
    },
    {
        "name": "a new worker makes a new sandbox instead of re-attaching (docs/02 section 4.3)",
        "edits": [(WORKSPACE, "var attached = await sandboxes.AttachAsync(key, ct);",
                   "var attached = ProviderResult<SandboxHandle>.Failure(\"not_found\", \"control: never re-attach\");")],
        "tests": [it("AgentResumeTests")],
        "expect": ["A_question_is_answered_after_the_agent_worker_is_restarted", "A_worker_killed_mid_step_resumes_from_the_same_sandbox"],
    },
    {
        "name": "the model unreachable is read as a failed session, a work failure (SP5 N1)",
        "edits": [(RUNTIMES, ": parsed.ApiError is not null ? ApiEnd(parsed.ApiStatus)", ": parsed.ApiError is \"control\" ? ApiEnd(parsed.ApiStatus)")],
        "tests": [it("With_the_model_unreachable")],
        "expect": ["With_the_model_unreachable_the_step_stops_resumably_rather_than_succeeding"],
    },
    {
        "name": "M3 follow-up 9: a cancelled step's activity is not waited for",
        "edits": [(WORKFLOW, "StepCancellation() => ActivityCancellationType.WaitCancellationCompleted;",
                   "StepCancellation() => ActivityCancellationType.TryCancel;")],
        "tests": [it("An_aborted_run_waits_for_its_agent_step_to_stop")],
        "expect": ["An_aborted_run_waits_for_its_agent_step_to_stop"],
    },
    {
        "name": "a read-only role's checkout is left writable (docs/04 section 3.7)",
        "edits": [(WORKSPACE, '        if (settings.WriteAccess == "none")\n            Must(await sandboxes.MakeReadOnlyAsync(',
                   '        if (settings.WriteAccess == "never")\n            Must(await sandboxes.MakeReadOnlyAsync(')],
        "tests": [it("A_role_with_no_write_access_cannot_change_its_checkout")],
        "expect": ["A_role_with_no_write_access_cannot_change_its_checkout"],
    },
    {
        "name": "a step token's signature is not checked",
        "edits": [(TOKENS, "if (!CryptographicOperations.FixedTimeEquals(signature, Sign(parts[0])))",
                   "if (signature.Length < 0 && !CryptographicOperations.FixedTimeEquals(signature, Sign(parts[0])))")],
        "tests": [(AGENT, None)],
        "expect": ["A_token_signed_with_another_key_is_refused", "A_token_whose_claims_were_changed_is_refused"],
    },
    {
        "name": "the credential broker grants what it should refuse (F5)",
        "edits": [(BROKER, "if (Refusal(actor, targetSystem, scope, ttl) is { } refusal)",
                   "if (Refusal(actor, targetSystem, scope, ttl) is { } refusal && refusal.Length < 0)")],
        "tests": [(BROKER_TESTS, None)],
        "expect": [("A_request_wider_than_the_broker_may_grant_is_refused_before_any_call", 5)],
    },
    # Added after the review of M4 (docs/build/m4-results.md section 10).
    {
        "name": "review 1: the model proxy forwards any path, to any host",
        "edits": [(PROXY, 'Allowed(auth).Contains($"{method} {path}") ?',
                   "method.Length > 0 ?")],
        "tests": [(AGENT, None), it("The_agent_cannot_forge_engine_state")],
        "expect": [("The_model_proxy_refuses_any_request_but_the_messages_api_and_never_sends_the_credential", 6),
                   "The_proxy_s_target_keeps_the_upstream_s_scheme_host_and_port", "The_agent_cannot_forge_engine_state_change_its_hooks_or_redirect_the_proxy"],
    },
    {
        "name": "review 2a: a later execution checks out a hidden reference the branch has moved past",
        "edits": [(WORKSPACE, "\n                        && Must(await vcs.DescendsFromAsync(repo, hiddenRevision, startRevision, ct), \"compare the hidden reference with the work branch\");", ";")],
        "tests": [it("A_later_execution_starts_from_the_branch")],
        "expect": ["A_later_execution_starts_from_the_branch_when_the_hidden_reference_is_behind_it"],
    },
    {
        "name": "review 2b: the work branch is moved to a commit that does not build on it",
        "edits": [(PUBLISHING, "if (!Must(await vcs.DescendsFromAsync(repo, head, startRevision, ct)", "if (head.Length < 0 && !Must(await vcs.DescendsFromAsync(repo, head, startRevision, ct)")],
        "tests": [it("A_final_commit_that_does_not_build_on_the_branch")],
        "expect": ["A_final_commit_that_does_not_build_on_the_branch_is_not_pushed_to_it"],
    },
    {
        "name": "review 3: a new sandbox resumes a session it does not hold instead of starting afresh",
        "edits": [(SESSION, "bool fresh = !checkout.Reattached;", "bool fresh = false;")],
        "tests": [it("A_lost_sandbox_is_replaced")],
        "expect": ["A_lost_sandbox_is_replaced_and_a_fresh_session_is_told_it_was_interrupted"],
    },
    {
        "name": "review 4: the step's timeout is not enforced during supervision",
        "edits": [(SESSION, "            if (await PastDeadlineAsync())\n            {\n                await FlushAsync();",
                   "            if (await PastDeadlineAsync() && deadline == default)\n            {\n                await FlushAsync();")],
        "tests": [it("A_step_past_its_timeout")],
        "expect": ["A_step_past_its_timeout_is_stopped_and_fails_as_out_of_time"],
    },
    {
        "name": "review 5a: resumes without progress are not capped",
        "edits": [(SESSION, "public const int ResumesWithoutProgress = 5;", "public const int ResumesWithoutProgress = 500;")],
        "tests": [it("Resumes_without_progress")],
        "expect": ["Resumes_without_progress_stop_for_a_person_after_the_cap"],
    },
    {
        "name": "review 5c: a permanent model error is read as resumable",
        "edits": [(RUNTIMES, "401 or 403 => SessionEnd.ModelRefused,", "401 or 403 => SessionEnd.ModelUnreachable,"),
                  (RUNTIMES, "        _ => SessionEnd.Failed,\n    };", "        _ => SessionEnd.ModelUnreachable,\n    };")],
        "tests": [(RUNTIME_TESTS, None)],
        "expect": [("A_model_api_error_ends_the_session_as_its_status_says", 4)],
    },
    {
        "name": "review 6: the hook command allows a call the engine gave no decision for",
        "edits": [(HOOK, "if (reply[\"decision\"]?.ToString() == \"allow\" ||", "if (reply[\"decision\"]?.ToString() != \"deny\" ||")],
        "tests": [(CLIENT_TESTS, None)],
        "expect": ["The_hook_command_fails_closed_on_an_answer_with_no_decision"],
    },
    {
        "name": "review 7: hooks from the agent's own settings are allowed",
        "edits": [(RUNTIME, "[\"allowManagedHooksOnly\"] = true,", "[\"allowManagedHooksOnly\"] = false,")],
        "tests": [(RUNTIME_TESTS, None), it("The_agent_cannot_forge_engine_state")],
        "expect": ["Hooks_are_managed_settings_that_allow_no_other_hooks", "The_agent_cannot_forge_engine_state_change_its_hooks_or_redirect_the_proxy"],
    },
    {
        "name": "review 10: a sandbox is left behind when the step cannot answer",
        "edits": [(ACTIVITY, "catch (Exception e) when (e is StepWorkException or StepCannotAnswerException)", "catch (Exception e) when (e is StepWorkException)")],
        "tests": [it("Resumes_without_progress")],
        "expect": ["Resumes_without_progress_stop_for_a_person_after_the_cap"],
    },
    {
        "name": "review 11: a revoked step token still works",
        "edits": [(ENDPOINT, ".Unwrap().FirstOrDefault() is { Revoked: false };", ".Unwrap().FirstOrDefault() is not null;")],
        "tests": [(AGENT, None)],
        "expect": ["A_revoked_step_s_token_is_refused"],
    },
    {
        "name": "review 12: a step may open another step's question",
        "edits": [(ENDPOINT, "            return existing.StepKey == claims.StepKey\n", "            return existing.StepKey != \"\"\n")],
        "tests": [(AGENT, None)],
        "expect": ["A_question_of_another_step_is_not_shown"],
    },
    {
        "name": "review 14 / L5: engine_tools accepted as a runtime setting",
        "edits": [("src/Providers/FeatureFlow.Providers.ClaudeCode/ClaudeCodeRuntime.cs", "[\"model\", \"executable\", \"model_access\"]", "[\"model\", \"executable\", \"model_access\", \"engine_tools\"]")],
        "tests": [("tests/FeatureFlow.Hosting.Tests", None)],
        "expect": ["Engine_tools_is_refused_on_either_built_in_runtime"],
    },
    {
        "name": "a step is silent while it prepares, so Temporal starts it again",
        "edits": [(ACTIVITY, "TimeSpan.Zero, HeartbeatInterval);", "Timeout.InfiniteTimeSpan, HeartbeatInterval);")],
        "tests": [(AGENT, "FullyQualifiedName~ActivityTests")],
        "expect": ["A_step_heartbeats_while_its_sandbox_is_prepared"],
    },
    {
        "name": "a superseded attempt removes the newer one's sandbox and revokes its token",
        "edits": [("src/FeatureFlow.Engine.Agent/AgentStep.cs", "latest.Attempt != Attempt;", "latest.Attempt == \"control\";")],
        "tests": [(AGENT, "FullyQualifiedName~ActivityTests")],
        "expect": [("Only_the_latest_attempt_removes_the_steps_sandbox_and_revokes_its_token", 3)],
    },
    # Added after the re-check of the review (docs/build/m4-results.md section 10).
    {
        "name": "re-check N1a: an engine-unreachable stop is believed without the engine's own evidence",
        "edits": [(SESSION, "if (result.End == SessionEnd.EngineUnreachable && await LastContactAsync() is { } contact",
                   "if (result.End == \"control\" && await LastContactAsync() is { } contact")],
        "tests": [it("A_forged_engine_unreachable_stop_gets_no_resume")],
        "expect": ["A_forged_engine_unreachable_stop_gets_no_resume"],
    },
    {
        "name": "re-check N1b: a command's transcript and exit code are the agent's to write",
        "edits": [(SHELL, "chown -R root {dir} && chmod 700 {dir}",
                   "chown -R {User} {dir} && chmod 755 {dir}")],
        "tests": [it("The_agent_cannot_forge_engine_state")],
        "expect": ["The_agent_cannot_forge_engine_state_change_its_hooks_or_redirect_the_proxy"],
    },
    {
        "name": "re-check N2: a superseded hidden reference is overwritten, not kept",
        "edits": [(WORKSPACE, "                Must(await vcs.PushAsync(repo, kept, hiddenRevision, null, null, ct), \"keep the superseded commits\");",
                   "                _ = kept;")],
        "tests": [it("A_later_execution_starts_from_the_branch")],
        "expect": ["A_later_execution_starts_from_the_branch_when_the_hidden_reference_is_behind_it"],
    },
    {
        "name": "re-check N3: a hook that gates nothing blocks when it gets no decision",
        "edits": [(HOOK, " || hook != \"pre_tool_use\" && reply[\"decision\"]?.ToString() != \"deny\"", "")],
        "tests": [(CLIENT_TESTS, None)],
        "expect": [("A_hook_that_gates_nothing_does_not_block_on_an_answer_with_no_decision", 3)],
    },
]


if __name__ == "__main__":
    main(CONTROLS)
