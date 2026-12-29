namespace FeatureFlow.Model;

/// <summary>A position in a source file. Lines and columns start at 1.</summary>
public sealed record SourceLocation(string File, int Line, int Column)
{
    public override string ToString() => $"{File}:{Line}:{Column}";
}

public enum Severity
{
    Error,
    Warning,
}

/// <summary>
/// One finding of a numbered check. <see cref="Check"/> is the check's number, which never changes.
/// </summary>
public sealed record Diagnostic(int Check, Severity Severity, string Message, SourceLocation? Location = null, string? StepId = null)
{
    public bool Blocks => Severity == Severity.Error;

    public override string ToString()
    {
        var where = Location is null ? "" : $"{Location}: ";
        var step = StepId is null ? "" : $"[{StepId}] ";
        var kind = Blocks ? "error" : "warning";
        return $"{where}{kind} check {Check} ({Checks.Title(Check)}): {step}{Message}";
    }
}

/// <summary>The numbers and titles of the checks on templates, plans and patches. <c>docs/09</c> section 2 says what each one checks.</summary>
public static class Checks
{
    public const int Schema = 1;
    public const int UnknownAction = 2;
    public const int DuplicateId = 3;
    public const int UndeclaredParameter = 4;
    public const int Expression = 5;
    public const int Outcomes = 6;
    public const int OutcomeRouted = 7;
    public const int RouteTarget = 8;
    public const int Reachable = 9;
    public const int CycleExit = 10;
    public const int ArtifactProducer = 11;
    public const int EvidenceType = 12;
    public const int WriteAccess = 13;
    public const int Fragment = 14;
    public const int ParallelRoutes = 15;
    public const int DecisionType = 16;
    public const int PlanSize = 17;
    public const int RequiredParameters = 18;
    public const int ReferenceResolves = 19;
    // 20 (a repository's library section adds only) is retired with the section; numbers are not reused.
    public const int Providers = 21;
    public const int LockedCap = 22;
    public const int EngineMerge = 23;
    public const int BranchProtection = 24;
    public const int PatchBaseRevision = 25;
    public const int PatchResumeAt = 26;
    public const int PatchProposer = 27;
    public const int PatchLoadChecks = 28;
    public const int PatchProtected = 29;
    public const int PatchFloor = 30;
    public const int StepInputs = 31;
    public const int ConsumedArtifacts = 32;
    public const int TierTags = 33;
    public const int UnusedParameter = 34;
    public const int WorkBranch = 36;
    public const int FailureRouteArtifact = 37;
    public const int OneRepository = 38;
    public const int BranchDependencies = 39;
    public const int ChildRepositories = 40;

    static readonly Dictionary<int, string> Titles = new()
    {
        [1] = "schema conformance",
        [2] = "unknown action or construct",
        [3] = "duplicate step id",
        [4] = "undeclared parameter",
        [5] = "expression",
        [6] = "declared outcomes",
        [7] = "every outcome routed",
        [8] = "route target",
        [9] = "reachability",
        [10] = "cycle without a route out",
        [11] = "consumed artifact producer",
        [12] = "evidence type produced by an agent, a decision or an import",
        [13] = "write access and tools",
        [14] = "fragment",
        [15] = "parallel branch routes",
        [16] = "decision type declared",
        [17] = "plan size",
        [18] = "required parameters bound",
        [19] = "library reference resolves",
        [21] = "configured providers",
        [22] = "organisation cap",
        [23] = "engine merge into a default branch",
        [24] = "default branch protection",
        [25] = "patch base revision current",
        [26] = "patch resume_at exists",
        [27] = "patch proposer may use the operation",
        [28] = "patch result passes the load checks",
        [29] = "patch touches protected content or an unlisted role",
        [30] = "patch relaxes a safety floor",
        [31] = "step inputs satisfy the action's contract",
        [32] = "consumed artifacts exist",
        [33] = "tier tags match the manifest",
        [34] = "unused parameter",
        [36] = "work branch is the default or parent branch",
        [37] = "a failure route enters a step without an artifact it consumes",
        [38] = "one repository",
        [39] = "branch dependencies",
        [40] = "a child's repositories are among its parent's",
    };

    public static string Title(int check) => Titles.TryGetValue(check, out var title) ? title : "check";

    /// <summary>An unused parameter only warns, since it changes nothing in the run; every other check blocks.</summary>
    public static Severity SeverityOf(int check) => check is UnusedParameter ? Severity.Warning : Severity.Error;
}

/// <summary>An append-only list of diagnostics, with the severity taken from the check number.</summary>
public sealed class DiagnosticBag : IReadOnlyList<Diagnostic>
{
    readonly List<Diagnostic> items = [];

    public void Add(int check, string message, SourceLocation? location = null, string? stepId = null) =>
        items.Add(new Diagnostic(check, Checks.SeverityOf(check), message, location, stepId));

    public void AddRange(IEnumerable<Diagnostic> diagnostics) => items.AddRange(diagnostics);

    public bool HasErrors => items.Any(d => d.Blocks);

    public Diagnostic this[int index] => items[index];
    public int Count => items.Count;
    public IEnumerator<Diagnostic> GetEnumerator() => items.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
