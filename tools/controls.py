"""What the control scripts share, and the quick check of all of them ("Verify, do not assert", CONTRIBUTING.md).

A control breaks one rule in the source, runs the tests that guard it, records which fail, restores the source, and runs
the same tests again. It holds when its named tests fail while the rule is broken and every test passes after the restore.
A control is a dict:

  name    what is broken
  edits   (file, text, replacement): the text must occur exactly once in the file when the edit is made; with a fourth
          member, EVERY, at least once, and all are replaced
  tests   a test project, or (project, filter)
  expect  the tests that must fail: a name stands for all of a theory's cases, or for those whose arguments start as it
          gives them; (name, n) asks for at least n cases
  only    optional, True: no other test may fail

The controls run in a temporary copy of the working tree, uncommitted changes included, so the tree itself is never broken,
however a run ends. Several scripts can run at once, each with its own Temporal server where it needs one.

Usage, from anywhere:
  python3 tools/controls.py                    the quick check: every edit of every script matches the source and every
                                               test it names exists. Builds and breaks nothing; takes seconds.
  python3 tools/check_<which>_controls.py [name ...]   runs that script's controls, or those whose name contains a given
                                               text, and lists at the end each that does not hold.
Exit status 1 if anything is stale or does not hold.
"""
import functools
import glob
import importlib
import os
import re
import shutil
import signal
import subprocess
import sys
import tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EVERY = "every"
# A broken rule can leave a test waiting for ever. The longest test project takes a few minutes.
LIMIT_MINUTES = 10
# Tests a provider's test class inherits.
CONTRACTS = "src/FeatureFlow.Providers.Contracts"


def read(path):
    with open(path, encoding="utf-8") as f:
        return f.read()


def write(path, text):
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write(text)


def broken_files(control, root):
    """The files the control edits, by path, as it breaks them; and what is wrong with its edits."""
    files, problems = {}, []
    if not control["edits"]:
        problems.append("it edits nothing")
    for path, old, new, *every in control["edits"]:
        full = os.path.join(root, path)
        if not os.path.exists(full):
            problems.append(f"{path} does not exist")
            continue
        text = files.get(path) or read(full)
        count = text.count(old)
        if count == 0 or count > 1 and not every:
            problems.append(f"the text to replace occurs {count} times in {path}: {old.strip().splitlines()[0]}")
        files[path] = text.replace(old, new)
    return files, problems


# ---- The quick check ----

@functools.cache
def source(folder):
    return "\n".join(read(p) for p in glob.glob(os.path.join(ROOT, folder, "**", "*.cs"), recursive=True)
                     if not re.search(r"[\\/](bin|obj)[\\/]", p))


def names(folder):
    return {os.path.splitext(f)[0] for f in os.listdir(os.path.join(ROOT, folder))}


def missing_tests(control):
    """The projects, filters and tests a control names that do not exist."""
    problems, texts = [], [source(CONTRACTS)]
    for project, test_filter in map(project_and_filter, control["tests"]):
        text = source(project)
        if not text:
            problems.append(f"there is no test project {project}")
        texts.append(text)
        for name in re.findall(r"FullyQualifiedName~([\w.]+)", test_filter or ""):
            if not all(part in text or part in texts[0] for part in name.split(".")):
                problems.append(f"no test of {project} matches the filter {name}")
    text = "\n".join(texts)
    cases = names("library/std/tests") | names("tests/histories")
    if not control["expect"]:
        problems.append("it expects no test to fail")
    for expected in control["expect"]:
        name = expected[0] if isinstance(expected, tuple) else expected
        method, _, arguments = name.partition("(")
        if not re.search(rf"\b{method}\(", text) or any(f'"{a}"' not in text and a not in cases for a in re.findall(r'"([^"]*)"', arguments)):
            problems.append(f"the test {name} does not exist")
    return problems


def check():
    sys.path.insert(0, os.path.join(ROOT, "tools"))
    scripts = sorted(os.path.basename(p)[:-3] for p in glob.glob(os.path.join(ROOT, "tools", "check_*controls.py")))
    count = stale = 0
    for script in scripts:
        for control in importlib.import_module(script).CONTROLS:
            count += 1
            problems = broken_files(control, ROOT)[1] + missing_tests(control)
            stale += bool(problems)
            for problem in problems:
                print(f"{script}.py: {control['name']}: {problem}")
    print(f"{count} controls in {len(scripts)} scripts, {stale} stale")
    return stale == 0


# ---- A full run ----

def project_and_filter(tests):
    return tests if isinstance(tests, tuple) else (tests, None)


def git(*args):
    out = subprocess.run(["git", *args], cwd=ROOT, capture_output=True, check=True).stdout.decode()
    return [line for line in out.split("\0") if line]


def copy_tree(target):
    """A clone of the repository at HEAD, with the working tree's uncommitted changes."""
    git("clone", "-q", ROOT, target)
    for path in git("diff", "--name-only", "-z", "HEAD") + git("ls-files", "--others", "--exclude-standard", "-z"):
        if os.path.exists(os.path.join(ROOT, path)):
            os.makedirs(os.path.dirname(os.path.join(target, path)), exist_ok=True)
            shutil.copyfile(os.path.join(ROOT, path), os.path.join(target, path))
        else:
            os.remove(os.path.join(target, path))


def run_limited(command, root, env):
    """The command's exit status, None when it was stopped at the time limit, and its output."""
    # A file, not a pipe: a compiler server the command leaves behind would hold a pipe open.
    with tempfile.TemporaryFile() as out:
        process = subprocess.Popen(command, cwd=root, env=env, stdout=out, stderr=subprocess.STDOUT, start_new_session=True)
        try:
            code = process.wait(LIMIT_MINUTES * 60)
        except subprocess.TimeoutExpired:
            code = None
            if os.name == "nt":
                subprocess.run(["taskkill", "/F", "/T", "/PID", str(process.pid)], capture_output=True)
            else:
                os.killpg(process.pid, signal.SIGKILL)
            process.wait()
        out.seek(0)
        return code, out.read().decode("utf-8", errors="replace").replace("\r\n", "\n")


def failing_tests(tests, root):
    failing = set()
    # A build node that outlives the run would hold the copy's files open.
    env = {**os.environ, "MSBUILDDISABLENODEREUSE": "1"}
    for project, test_filter in map(project_and_filter, tests):
        command = ["dotnet", "test", project] + (["--filter", test_filter] if test_filter else [])
        code, output = run_limited(command, root, env)
        failed = re.findall(r"^\s+Failed [\w.]+\.(\w+(?:\(.*\))?) \[", output, re.M)
        failing.update(failed)
        if code is None:
            failing.add(f"({project} did not finish in {LIMIT_MINUTES} minutes)")
        elif code != 0 and not failed:
            failing.add(f"(build or run of {project} failed)")
        if code is None or code != 0 and not failed:
            print(output[-3000:], flush=True)
    return failing


def matches(expected, failing):
    name, count = expected if isinstance(expected, tuple) else (expected, 1)
    return sum(f == name or f.startswith(name if "(" in name else name + "(") for f in failing) >= count


def holds(control, root):
    broken, problems = broken_files(control, root)
    if problems:
        print(f"STALE: {control['name']}\n  " + "\n  ".join(problems), flush=True)
        return False
    originals = {path: read(os.path.join(root, path)) for path in broken}
    for path, text in broken.items():
        write(os.path.join(root, path), text)
    failing = failing_tests(control["tests"], root)
    for path, text in originals.items():
        write(os.path.join(root, path), text)
    restored = failing_tests(control["tests"], root)

    passed = [t for t in control["expect"] if not matches(t, failing)]
    others = [f for f in failing if not any(matches(t[0] if isinstance(t, tuple) else t, {f}) for t in control["expect"])] if control.get("only") else []
    ok = not passed and not others and not restored
    print(f"{'ok' if ok else 'DOES NOT HOLD'}: {control['name']}", flush=True)
    print(f"  failing while broken: {sorted(failing)}", flush=True)
    if passed:
        print(f"  expected to fail but passed: {passed}", flush=True)
    if others:
        print(f"  not expected to fail: {sorted(others)}", flush=True)
    print(f"  failing after restore: {sorted(restored) or 'none'}", flush=True)
    return ok


def main(controls):
    # Test output holds characters a Windows console's encoding lacks.
    sys.stdout.reconfigure(errors="replace")
    wanted = sys.argv[1:]
    chosen = [c for c in controls if not wanted or any(w in c["name"] for w in wanted)]
    if not chosen:
        sys.exit(f"no control's name contains {' or '.join(wanted)}")
    # Outside the working tree: a clone inside it breaks the layout tests.
    folder = tempfile.mkdtemp(prefix="ff-controls-")
    try:
        root = os.path.join(folder, "copy")
        copy_tree(root)
        failed = [c["name"] for c in chosen if not holds(c, root)]
    finally:
        shutil.rmtree(folder, ignore_errors=True)
    print(f"\n{len(chosen) - len(failed)} of {len(chosen)} controls hold" + "".join(f"\n  does not hold: {name}" for name in failed), flush=True)
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    sys.exit(0 if check() else 1)
