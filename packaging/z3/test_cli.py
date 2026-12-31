"""Exercise an aorg archive or installed command. Only the test driver needs Python."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import time
import tarfile
import tempfile
import zipfile


def check(condition, message):
    if not condition:
        raise AssertionError(message)


def unpack(archive, work):
    exe = work / ("aorg.exe" if os.name == "nt" else "aorg")
    if os.name == "nt":
        with zipfile.ZipFile(archive) as package:
            check(package.namelist() == [exe.name], package.namelist())
            exe.write_bytes(package.read(exe.name))
    else:
        with tarfile.open(archive) as package:
            check(package.getnames() == [exe.name], package.getnames())
            member = package.getmember(exe.name)
            check(member.isfile(), member)
            exe.write_bytes(package.extractfile(member).read())
            exe.chmod(member.mode)

    return exe


def exercise(exe, work):
    print(f"Testing bundled SMT via {exe}", flush=True)
    spec = work / "smoke.aorg"
    shutil.copyfile(Path(__file__).with_name(spec.name), spec)
    cache = work / "solver cache"
    env = dict(os.environ, PATH="", AORG_SOLVER_CACHE=str(cache), NO_COLOR="1")
    env.pop("AORG_SMT_SOLVER", None)

    def run(*args, expected=0, **overrides):
        result = subprocess.run([str(exe), *args], cwd=work, env={**env, **overrides},
                                capture_output=True, encoding="utf-8", errors="replace", timeout=120)
        print(f"aorg {' '.join(args)} exited {result.returncode}", flush=True)
        check(result.returncode == expected, result.stdout + result.stderr)
        return result

    run("--version")
    disabled = run("prove", spec.name, AORG_SMT_SOLVER="none", expected=1)
    check("UNAVAILABLE" in disabled.stderr, disabled.stderr)
    check(not cache.exists(), "Unused or disabled solver was extracted")

    if os.name != "nt":
        shared = work / "shared"
        shared.mkdir()
        shared.chmod(0o777)
        unsafe = run("prove", spec.name, expected=1, TMPDIR=str(shared),
                     AORG_SOLVER_CACHE=str(shared / "cache"))
        check("Shared writable solver cache path" in unsafe.stderr, unsafe.stderr)

    # Check the same default cache a user gets before isolating destructive cache tests.
    default = run("prove", spec.name, "--json", AORG_SOLVER_CACHE="")
    check("bundled Z3" in json.loads(default.stdout)["Solver"], default.stdout)

    aliased = work / "unused" / ".." / cache.name
    export = run("prove", spec.name, "--emit-smt", "evidence", "--json", AORG_SOLVER_CACHE=str(aliased))
    proof = json.loads(export.stdout)
    check(proof["SolverAvailable"] and "bundled Z3" in proof["Solver"], proof)
    check(proof["SolverQueries"] > 0 and proof["Obligations"][0]["Status"] == "Proved", proof)
    print(f'{proof["Solver"]} proved Gate.Safe with {proof["SolverQueries"]} queries')
    solver, = cache.glob("*/z3.exe" if os.name == "nt" else "*/z3")
    digest = hashlib.sha256(solver.read_bytes()).hexdigest()
    check(digest == solver.parent.name, "Extracted solver checksum mismatch")
    modified = solver.stat().st_mtime_ns

    replay = run("prove", spec.name, "--check-smt", "evidence", "--json")
    check("[SMT] Checked" in replay.stderr, replay.stderr)
    decision = run("verify", spec.name, "--backend", "z3")
    check("1 decision(s) proved via bundled Z3" in decision.stdout, decision.stdout)
    run("build", spec.name, "--backend", "z3", "--strict", "-o", "org.json")
    attestation = json.loads((work / "org.json").read_text(encoding="utf-8-sig"))["attestation"]
    z3, = [e for e in attestation["certificate"]["engines"] if e["name"] == "z3"]
    check(attestation["tier"] == "strict_formal" and z3["passed"] and z3["completed"]
          and z3["decisionsChecked"] == 1 and not z3["decisionsSkipped"], z3)
    check(solver.stat().st_mtime_ns == modified, "Replaced a valid cached solver")

    # Remove the guard, then require a concrete failing trace after cache repair.
    broken = work / "broken.aorg"
    broken.write_text(spec.read_text().replace("require m.locked ", ""))
    # Windows on Arm can keep the translated image open briefly after exit.
    remove(solver)
    solver.write_bytes(b"damaged cache entry")
    result = json.loads(run("prove", broken.name, "--json", expected=1).stdout)
    check(hashlib.sha256(solver.read_bytes()).hexdigest() == digest, "Cache repair failed")
    failed = result["Obligations"][0]
    check(failed["Status"] == "Violated" and failed["Trace"], failed)
    check({"Name": "m.locked", "Value": "false"} in failed["Cti"]["Message"], failed)
    print("Verified replay, strict decision certificate, cache reuse and repair, and a real counterexample")


def remove(path):
    for attempt in range(21):
        try:
            if path.is_dir():
                shutil.rmtree(path)
            else:
                path.unlink()
            return
        except PermissionError:
            if os.name != "nt" or attempt == 20:
                raise
            time.sleep(0.25)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument("archive", nargs="?", type=Path)
    source.add_argument("--installed", action="store_true", help="Test aorg from PATH, including installer shims")
    args = parser.parse_args()

    # A hosted Windows runner's Temp can inherit a shared write ACL.
    # Use a unique directory in the same private tree as a normal install.
    base = os.environ["LOCALAPPDATA"] if os.name == "nt" else None
    directory = Path(tempfile.mkdtemp(prefix="aorg usage ", dir=base))
    try:
        if args.installed:
            # Locate the package manager's entry point before clearing PATH for each child.
            command = shutil.which("aorg.exe" if os.name == "nt" else "aorg")
            check(command, "Installed aorg command not found on PATH")
            exe = Path(command).absolute()
        else:
            exe = unpack(args.archive, directory)
        exercise(exe, directory)
    finally:
        remove(directory)
