using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;

namespace FeatureFlow.Validation;

/// <summary>
/// The load-phase checks of docs/09 section 2 on an expanded plan: 2 to 6, 8 to 13, 16, 17, 34 and 39.
/// Checks 1, 7, 14 and 15, and parts of 4 and 8, are found while the plan is read and expanded
/// (<see cref="PlanLoader"/>).
/// </summary>
public static class PlanValidator
{
    /// <summary>The reserved artifact name that stages the findings ledger's current view (LOG 63).</summary>
    public const string FindingsLedger = "findings_ledger";

    public static void Validate(Plan plan, LibrarySet libraries, DiagnosticBag diagnostics)
    {
        var structure = new StructureChecks(plan, diagnostics);
        var steps = new StepChecks(plan, libraries, diagnostics);
        var routes = new RouteChecks(plan, diagnostics);
        var expressions = new ExpressionChecks(plan, libraries, diagnostics);
        var artifacts = new ArtifactChecks(plan, libraries, diagnostics);

        structure.CheckIds();
        structure.CheckBranchDependencies();
        new ReferenceChecks(plan, libraries, diagnostics).CheckReferences();
        steps.CheckActionsAndOutcomes();
        routes.CheckGuards();
        expressions.CheckExpressions();
        routes.CheckReachability();
        routes.CheckCleanUpTargets();
        routes.CheckCycles();
        artifacts.CheckArtifacts();
        artifacts.CheckFailureRoutes();
        steps.CheckWriteAccess();
        steps.CheckDecisionTypes();
        steps.CheckTracker();
        structure.CheckSize();
        expressions.CheckUnusedParameters();
    }
}
