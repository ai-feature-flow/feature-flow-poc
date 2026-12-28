namespace FeatureFlow.Engine;

/// <summary>
/// How a person reaches a session (docs/04 section 4.4): a hand-off to their own agent tool on their machine.
/// The engine has made the branch; the person checks it out, fetches the session (prompt, drafts, context), runs the
/// checks, commits, pushes and submits, through the CLI or the engine MCP server it serves, both authenticated as the
/// person through the API.
/// </summary>
internal static class SessionHandOff
{
    public static string Instructions(SessionOpen s)
    {
        var checks = s.ChecksFrom.Count == 0
            ? "  (this session names no checks)\n"
            : string.Concat(s.ChecksFrom.Select(c => $"  ff session check {s.SessionId} {c}\n"));
        var files = string.Join(", ", s.Files.Select(f => $"{(s.Folder.Length == 0 ? "" : s.Folder + "/")}{f.Path} ({f.Artifact})"));
        return $"""
            Session {s.SessionId}: write {files} on branch {s.Branch} of {s.Repository}.
              git fetch origin {s.Branch} && git switch {s.Branch}
              ff session fetch {s.SessionId} --out .ff-session      # the prompt, drafts and context
            Before submitting, commit and push, then run the later steps' checks on that commit:
            {checks}  ff session submit {s.SessionId}                # submits the commit at HEAD
            Or give your agent tool the engine's MCP server: ff session mcp (tools session_fetch, session_check, session_submit).
            """;
    }
}
