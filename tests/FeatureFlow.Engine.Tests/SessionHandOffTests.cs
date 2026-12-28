using FeatureFlow.Interpreter.Wire;

namespace FeatureFlow.Engine.Tests;

/// <summary>What a person is told when a session opens (docs/04 section 4.4).</summary>
public sealed class SessionHandOffTests
{
    static readonly SessionOpen Session = new("run-1", "plan", 1, "s-1", "w-1", "acme/api", "ff/session/run-1/w-1", "ff/run-1", null, "docs",
        [new SessionDocumentFile("spec.md", "spec", null, null), new SessionDocumentFile("plan.yaml", "plan", null, null)],
        "Write the spec.", new Dictionary<string, string>(), ["check_spec", "check_plan"], "submitted", null);

    [Fact]
    public void The_instructions_name_the_files_the_branch_the_checks_and_the_commands()
    {
        Assert.Equal("""
            Session s-1: write docs/spec.md (spec), docs/plan.yaml (plan) on branch ff/session/run-1/w-1 of acme/api.
              git fetch origin ff/session/run-1/w-1 && git switch ff/session/run-1/w-1
              ff session fetch s-1 --out .ff-session      # the prompt, drafts and context
            Before submitting, commit and push, then run the later steps' checks on that commit:
              ff session check s-1 check_spec
              ff session check s-1 check_plan
              ff session submit s-1                # submits the commit at HEAD
            Or give your agent tool the engine's MCP server: ff session mcp (tools session_fetch, session_check, session_submit).
            """, SessionHandOff.Instructions(Session), ignoreLineEndingDifferences: true);
    }

    [Fact]
    public void A_session_with_no_folder_or_checks_says_so()
    {
        var text = SessionHandOff.Instructions(Session with { Folder = "", ChecksFrom = [] });

        Assert.Contains("write spec.md (spec), plan.yaml (plan) on", text, StringComparison.Ordinal);
        Assert.Contains("(this session names no checks)", text, StringComparison.Ordinal);
    }
}
