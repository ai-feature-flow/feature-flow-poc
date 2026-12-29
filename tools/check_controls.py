"""Control runs for the M1 load checks ("Verify, do not assert", CONTRIBUTING.md; tools/controls.py says what a control is).

For each of checks 1 to 17, turns that check's errors into warnings (check 34) wherever the plan is read, expanded and
validated. A check is shown to be what its mutations (tests/FeatureFlow.Validation.Tests) depend on when exactly its own
mutations fail.

Usage, from anywhere:  python3 tools/check_controls.py [name ...]
Takes about ten minutes.
"""
import glob
import os
import re

from controls import EVERY, ROOT, main, read

VALIDATION_TESTS = "tests/FeatureFlow.Validation.Tests"
MUTATION = "Mutation_triggers_its_check_and_no_other"
SOURCES = {path: read(os.path.join(ROOT, path)) for project in ("Model", "Library", "Validation")
           for path in sorted(os.path.relpath(p, ROOT).replace(os.sep, "/")
                              for p in glob.glob(os.path.join(ROOT, f"src/FeatureFlow.{project}/**/*.cs"), recursive=True))}
MUTATIONS = re.findall(r'\["(\w+)"\] = new\((\d+),', read(os.path.join(ROOT, VALIDATION_TESTS, "MutationTests.cs")))
CHECKS = ["Schema", "UnknownAction", "DuplicateId", "UndeclaredParameter", "Expression", "Outcomes", "OutcomeRouted", "RouteTarget", "Reachable",
          "CycleExit", "ArtifactProducer", "EvidenceType", "WriteAccess", "Fragment", "ParallelRoutes", "DecisionType", "PlanSize"]


def control(check, constant):
    add = f".Add(Checks.{constant},"
    return {
        "name": f"check {check} ({constant}) only warns",
        "edits": [(path, add, ".Add(Checks.UnusedParameter,", EVERY) for path, text in SOURCES.items() if add in text],
        "tests": [(VALIDATION_TESTS, f"FullyQualifiedName~MutationTests.{MUTATION}")],
        "expect": [f'{MUTATION}(name: "{name}")' for name, number in MUTATIONS if int(number) == check],
        "only": True,
    }


CONTROLS = [control(check, constant) for check, constant in enumerate(CHECKS, 1)]


if __name__ == "__main__":
    main(CONTROLS)
