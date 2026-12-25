#!/usr/bin/env python3
"""Check every starter organization in templates/: files, proofs and a real run with mock tools."""
from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import re
import shlex
import signal
import socket
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request


ROOT = Path(__file__).resolve().parents[1]
TYPES = {
    "object": dict, "array": list, "string": str, "boolean": bool, "integer": int,
}
SCALARS = {
    "Int": lambda v: isinstance(v, int) and not isinstance(v, bool),
    "Float": lambda v: isinstance(v, (int, float)) and not isinstance(v, bool),
    "Bool": lambda v: isinstance(v, bool),
    "Str": lambda v: isinstance(v, str),
    "Id": lambda v: isinstance(v, str) and v != "",
    "Hash": lambda v: isinstance(v, str),
}


class TemplateError(Exception):
    """One or more problems in a template."""


def split_command(command: str) -> list[str]:
    return shlex.split(command, posix=os.name != "nt")


def schema_errors(value, rule: dict, root: dict, where: str) -> list[str]:
    """Validate against the JSON Schema keywords used by templates/schema.json."""
    if "$ref" in rule:
        return schema_errors(value, root["$defs"][rule["$ref"].removeprefix("#/$defs/")], root, where)
    expected = rule.get("type")
    if expected and (not isinstance(value, TYPES[expected]) or expected == "integer" and isinstance(value, bool)):
        return [f"{where}: expected {expected}"]
    errors = []
    if "const" in rule and value != rule["const"]:
        errors.append(f"{where}: expected {rule['const']!r}")
    if "enum" in rule and value not in rule["enum"]:
        errors.append(f"{where}: expected one of {rule['enum']}")
    if isinstance(value, str):
        if len(value.strip()) < rule.get("minLength", 0):
            errors.append(f"{where}: must not be empty")
        if len(value) > rule.get("maxLength", len(value)):
            errors.append(f"{where}: longer than {rule['maxLength']} characters")
        if "pattern" in rule and not re.search(rule["pattern"], value):
            errors.append(f"{where}: {value!r} does not match {rule['pattern']}")
    if isinstance(value, list):
        if len(value) < rule.get("minItems", 0):
            errors.append(f"{where}: needs at least {rule['minItems']} item(s)")
        for index, item in enumerate(value):
            errors += schema_errors(item, rule.get("items", {}), root, f"{where}[{index}]")
    if isinstance(value, dict):
        if not rule.get("minProperties", 0) <= len(value) <= rule.get("maxProperties", len(value)):
            errors.append(f"{where}: wrong number of fields")
        properties, extra = rule.get("properties", {}), rule.get("additionalProperties", True)
        errors += [f"{where}: missing {name!r}" for name in rule.get("required", []) if name not in value]
        for name, item in value.items():
            if name in properties:
                errors += schema_errors(item, properties[name], root, f"{where}.{name}")
            elif extra is False:
                errors.append(f"{where}: unknown field {name!r}")
            elif isinstance(extra, dict):
                errors += schema_errors(item, extra, root, f"{where}.{name}")
    return errors


def nodes(tree, kind: str):
    """Every node of one `$type` in the compiled spec."""
    if isinstance(tree, dict):
        if tree.get("$type") == kind:
            yield tree
        for child in tree.values():
            yield from nodes(child, kind)
    elif isinstance(tree, list):
        for child in tree:
            yield from nodes(child, kind)


def field_errors(values: dict, fields: list[dict], enums: dict, where: str, *, partial: bool) -> list[str]:
    declared = {field["name"]: field for field in fields}
    errors = [f"{where}: no field {name!r}" for name in values if name not in declared]
    for name, field in declared.items():
        if name not in values:
            if not partial and not field.get("isOptional"):
                errors.append(f"{where}: missing field {name!r}")
            continue
        kind = field["typeName"]
        valid = SCALARS.get(kind, lambda v, kind=kind: kind not in enums or v in enums[kind])
        if not valid(values[name]):
            errors.append(f"{where}: {name!r} is not a valid {kind}")
    return errors


def consistency_errors(folder: str, template: dict, scenario: dict, ir: dict) -> list[str]:
    """Compare the JSON files with the compiled organization."""
    errors = []
    enums = {e["name"]: e["values"] for e in ir["enums"]}
    messages = {m["name"]: m["fields"] for m in ir["messages"]}
    tasks = {t["name"]: t for t in ir["roleTasks"]}
    roles = {r["name"] for r in ir["roles"]}
    internal = roles | {a["name"] for a in ir["actors"] + ir["agents"]}
    inputs = {(i["externalName"], i["msgType"], i["targetActor"]) for v in ir["verifications"] for i in v["externalEmits"]}
    irreversible = {t["name"]: "irreversible" in t["effect"].lower() for t in ir["tools"]}
    operations = {f"{t['name']}.{op['name']}" for t in ir["tools"] if irreversible[t["name"]] for op in t["opDecls"]}
    handled = {(source, h["msgType"], actor["name"]) for actor in ir["actors"] for h in actor["handlers"]
               if h["handlerKind"] == "message" for source in h["allowedSources"]}
    published = {e["msgType"] for e in nodes(ir["actors"], "emit") if "External" in e["targets"]}

    if template["id"] != folder:
        errors.append(f"template.json: id {template['id']!r} must match the folder name {folder!r}")
    if template["needsModel"] != bool(ir["agents"] or ir["judges"]):
        errors.append("template.json: needsModel does not match the agents and judges in org.aorg")
    listed = {t["name"]: t["irreversible"] for t in template["tools"]}
    if listed != irreversible or len(listed) != len(template["tools"]):
        errors.append(f"template.json: tools {listed} do not match org.aorg {irreversible}")
    named = [r["name"] for r in template["roles"]]
    if sorted(named) != sorted(roles):
        errors.append(f"template.json: roles {sorted(named)} do not match org.aorg {sorted(roles)}")

    for route in sorted(handled):
        if route[0] not in internal and route not in inputs:
            errors.append(f"org.aorg: `{route[0]}: {route[1]} -> {route[2]}` is not an `input` in any verify block")
    approved = {f"{e['toolName']}.{e['opName']}" for v in ir["verifications"] for e in v["effects"]
                if any(call["funcName"] == "approved_by" for call in nodes(e["predicate"], "call"))}
    errors += [f"org.aorg: no verify block proves who approves {op}" for op in sorted(operations - approved)]

    def check_send(send: dict, where: str) -> None:
        if (send["sender"], send["message"], send["target"]) not in inputs:
            errors.append(f"{where}: `{send['sender']}: {send['message']} -> {send['target']}` "
                          "is not an `input` in any verify block")
        elif send["message"] in messages:
            errors.extend(field_errors(send["payload"], messages[send["message"]], enums, where, partial=False))

    check_send(template["start"], "template.json start")
    scenarios = scenario["scenarios"]
    for path in ("happy", "refusal"):
        if not any(s["path"] == path for s in scenarios):
            errors.append(f"scenario.json: needs a {path} path")
    exercised = {call for s in scenarios if s["path"] == "happy" for call in s["irreversibleCalls"]}
    errors += [f"scenario.json: no happy path uses {op}" for op in sorted(operations - exercised)]
    for case in scenarios:
        label = f"scenario {case['name']!r}"
        if case["path"] == "refusal" and case["irreversibleCalls"]:
            errors.append(f"{label}: a refusal path must not make irreversible calls")
        errors += [f"{label}: unknown irreversible call {call}" for call in case["irreversibleCalls"] if call not in operations]
        if not any("send" in step for step in case["steps"]) or not any("expectOutput" in step for step in case["steps"]):
            errors.append(f"{label}: needs at least one send and one expectOutput")
        for number, step in enumerate(case["steps"], 1):
            (kind, body), = step.items()
            where = f"{label} step {number} ({kind})"
            if kind == "send":
                check_send(body, where)
            elif kind == "expectOutput":
                if body["message"] not in published:
                    errors.append(f"{where}: {body['message']} is never sent to External")
                else:
                    errors += field_errors(body["fields"], messages[body["message"]], enums, where, partial=True)
            elif body["task"] not in tasks or not any(h[:2] == (body["role"], body["task"]) for h in handled):
                errors.append(f"{where}: {body['role']} never answers {body['task']}")
            elif kind == "expectTask":
                errors += field_errors(body.get("context", {}), tasks[body["task"]]["params"], enums, where, partial=True)
            else:
                errors += field_errors(body["response"], tasks[body["task"]]["responseFields"], enums, where, partial=False)
    return errors


def with_clock(source: str, clock: dict[str, str]) -> str:
    """Shorten durations so deadlines and reminders happen while the scenario runs."""
    for long, short in clock.items():
        source, count = re.subn(rf"\b(sla|after|every)(\s+){re.escape(long)}\b", rf"\g<1>\g<2>{short}", source)
        if not count:
            raise TemplateError(f"clock: org.aorg has no duration {long}")
    return source


def read_json(path: Path, definition: str, schema: dict) -> dict:
    try:
        value = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as error:
        raise TemplateError(f"{path.name}: {error}") from error
    if errors := schema_errors(value, schema["$defs"][definition], schema, path.name):
        raise TemplateError("\n".join(errors))
    return value


def run(command: list[str], timeout: float) -> subprocess.CompletedProcess:
    try:
        return subprocess.run(command, cwd=ROOT, text=True, encoding="utf-8", errors="replace",
                              stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=timeout)
    except (OSError, subprocess.TimeoutExpired) as error:
        raise TemplateError(f"{' '.join(command)}: {error}") from error


def verify_org(aorg: list[str], source: Path, timeout: float) -> None:
    command = [*aorg, "verify", str(source), "--fail-on-vacuity"]
    result = run([*command, "--json"], timeout)
    try:
        passed = json.loads(result.stdout).get("Passed") is True
    except ValueError:
        passed = False
    if result.returncode != 0 or not passed:
        # The JSON report leaves out static analysis errors.
        details = run(command, timeout).stdout.split("[MATRIX]")[0]
        raise TemplateError("aorg verify failed\n" + details[-4000:].rstrip())


def compile_org(aorg: list[str], source: Path, work: Path, timeout: float) -> dict:
    bundle = work / f"{source.parent.name}.orgir.json"
    result = run([*aorg, "build", str(source), "-o", str(bundle)], timeout)
    if result.returncode != 0 or not bundle.is_file():
        raise TemplateError("aorg build failed\n" + result.stdout[-4000:])
    return json.loads(bundle.read_text(encoding="utf-8"))["ir"]


class Server:
    """A throwaway multi-org server with mock tools."""

    def __init__(self, command: list[str], work: Path, timeout: float):
        self.command, self.work, self.timeout = command, work, timeout
        self.log = work / "server.log"
        self.process: subprocess.Popen | None = None
        self.http = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    def __enter__(self) -> "Server":
        # Another process can take the free port before the server binds it.
        for _ in range(3):
            if self._start():
                return self
        raise TemplateError("aorg-server did not start\n" + self.log.read_text(encoding="utf-8", errors="replace")[-4000:])

    def _start(self) -> bool:
        with socket.socket() as probe:
            probe.bind(("127.0.0.1", 0))
            port = probe.getsockname()[1]
        self.base = f"http://127.0.0.1:{port}"
        with self.log.open("w", encoding="utf-8") as log:
            try:
                self.process = subprocess.Popen(
                    [*self.command, "--mode", "api", "--mock-tools", "--role-tasks", "deferred", "--port", str(port),
                     "--registry-dir", str(self.work / "registry")],
                    cwd=ROOT, stdout=log, stderr=subprocess.STDOUT, start_new_session=True)
            except OSError as error:
                raise TemplateError(f"{' '.join(self.command)}: {error}") from error
        deadline = time.monotonic() + self.timeout
        while self.process.poll() is None and time.monotonic() < deadline:
            try:
                self.call("GET", "/healthz")
                return True
            except (TemplateError, OSError):
                time.sleep(0.05)
        self.__exit__()
        return False

    def __exit__(self, *_) -> None:
        if self.process is None or self.process.poll() is not None:
            return
        self._signal(force=False)
        try:
            self.process.wait(10)
        except subprocess.TimeoutExpired:
            self._signal(force=True)
            self.process.wait()

    def _signal(self, force: bool) -> None:
        if os.name == "nt":
            self.process.kill() if force else self.process.terminate()
        else:
            os.killpg(self.process.pid, signal.SIGKILL if force else signal.SIGTERM)

    def call(self, method: str, path: str, body: dict | None = None, headers: dict | None = None):
        request = urllib.request.Request(
            self.base + path, method=method, data=None if body is None else json.dumps(body).encode(),
            headers={"Content-Type": "application/json", **(headers or {})})
        try:
            with self.http.open(request, timeout=self.timeout) as response:
                return json.loads(response.read())
        except urllib.error.HTTPError as error:
            detail = error.read().decode("utf-8", "replace")
            raise TemplateError(f"{method} {path} returned {error.code}: {detail[:1000]}") from error


def output_matches(detail: str, message: str, fields: dict) -> bool:
    """Match `Message(name=value, ...)` as the flight log prints it, with values cut to 36 characters."""
    if not detail.startswith(f"{message}("):
        return False
    body = ", " + detail[len(message) + 1:-1] + ", "
    for name, value in fields.items():
        text = "null" if value is None else str(value)
        text = text[:36] + "..." if len(text) > 36 else text
        if f", {name}={text}, " not in body:
            return False
    return True


def includes(actual: dict, expected: dict) -> bool:
    return all(name in actual and actual[name] == value for name, value in expected.items())


class ScenarioRun:
    def __init__(self, server: Server, org_id: str, step_timeout: float):
        self.server, self.org = server, f"/v1/orgs/{org_id}"
        self.org_id, self.step_timeout = org_id, step_timeout
        self.matched: set[int] = set()

    def play(self, source: str, case: dict) -> None:
        self.server.call("POST", f"{self.org}/deploy", {"aorgSource": with_clock(source, case.get("clock", {}))})
        try:
            for number, step in enumerate(case["steps"], 1):
                (kind, body), = step.items()
                try:
                    getattr(self, kind)(body)
                except TemplateError as error:
                    raise TemplateError(f"step {number} ({kind}): {error}") from error
            if leftover := self.pending():
                raise TemplateError(f"ended with unanswered tasks: {self.describe(leftover)}")
            calls = self.irreversible_calls()
            if calls != case["irreversibleCalls"]:
                raise TemplateError(f"expected irreversible calls {case['irreversibleCalls']}, got {calls}")
        finally:
            self.server.call("POST", f"{self.org}/pause", {})

    def send(self, body: dict) -> None:
        self.server.call(
            "POST", f"{self.org}/ingress/{body['target']}/{body['message']}",
            {"correlationId": self.org_id, "payload": body["payload"]}, {"X-Sender": body["sender"]})

    def expectTask(self, body: dict) -> None:
        self.wait_for_task(body)

    def respond(self, body: dict) -> None:
        task = self.wait_for_task(body)
        self.server.call("POST", f"{self.org}/role-tasks/{task['taskId']}/respond",
                         {"response": body["response"], "principal": f"{body['role']}@template"})

    def expectOutput(self, body: dict) -> None:
        def find():
            return next((index for index, output in enumerate(self.flights("EXTERNAL_OUT"))
                         if index not in self.matched and output_matches(output["detail"], body["message"], body["fields"])), None)

        self.matched.add(self.wait(find, lambda: f"no {body['message']} with {body['fields']}; outputs so far: "
                                   f"{[output['detail'] for output in self.flights('EXTERNAL_OUT')]}"))

    def wait_for_task(self, body: dict) -> dict:
        def find():
            return next((t for t in self.pending() if (t["roleName"], t["taskName"]) == (body["role"], body["task"])
                         and includes(t["contextArgs"], body.get("context", {}))), None)

        return self.wait(find, lambda: f"no {body['task']} task for {body['role']} with {body.get('context', {})}; "
                         f"waiting now: {self.describe(self.pending())}")

    def wait(self, find, explain):
        deadline = time.monotonic() + self.step_timeout
        while (found := find()) is None:
            if time.monotonic() > deadline:
                raise TemplateError(explain())
            time.sleep(0.05)
        return found

    def pending(self) -> list[dict]:
        return self.server.call("GET", f"{self.org}/role-tasks/pending")["pending"]

    def flights(self, kind: str) -> list[dict]:
        # Receipts omit what a reminder sends later, so read the flight log instead.
        return [flight for flight in self.server.call("GET", f"{self.org}/flights") if flight["eventKind"] == kind]

    def irreversible_calls(self) -> list[str]:
        return [flight["principal"].removeprefix("Tool:") for flight in self.flights("OUTBOX_IRREVERSIBLE_CALL")]

    @staticmethod
    def describe(tasks: list[dict]) -> str:
        return json.dumps([{"role": t["roleName"], "task": t["taskName"], "context": t["contextArgs"]} for t in tasks])


def check_template(folder: Path, schema: dict, aorg: list[str], server: Server, work: Path,
                   timeout: float, step_timeout: float) -> str:
    """Return a summary, or raise TemplateError."""
    template = read_json(folder / "template.json", "template", schema)
    scenario = read_json(folder / "scenario.json", "scenario", schema)
    org = folder / "org.aorg"
    if not org.is_file():
        raise TemplateError("org.aorg: missing")
    verify_org(aorg, org, timeout)
    if errors := consistency_errors(folder.name, template, scenario, compile_org(aorg, org, work, timeout)):
        raise TemplateError("\n".join(errors))
    source = org.read_text(encoding="utf-8")
    for case in scenario["scenarios"]:
        with_clock(source, case.get("clock", {}))
    if template["needsModel"]:
        return f"verified; {len(scenario['scenarios'])} scenario(s) NOT RUN because it needs a model"
    failures = []
    for index, case in enumerate(scenario["scenarios"], 1):
        try:
            ScenarioRun(server, f"{folder.name}-{index}", step_timeout).play(source, case)
        except TemplateError as error:
            failures.append(f"scenario {case['name']!r}: {error}")
    if failures:
        raise TemplateError("\n".join(failures))
    return f"verified; {len(scenario['scenarios'])} scenario(s) ran"


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("templates", nargs="*", help="only check these template folders")
    parser.add_argument("--templates-dir", type=Path, default=ROOT / "templates")
    parser.add_argument("--aorg", default=os.environ.get("AORG_COMMAND", "aorg"),
                        help="command for the CLI, with any arguments (env AORG_COMMAND)")
    parser.add_argument("--aorg-server", default=os.environ.get("AORG_SERVER_COMMAND", "aorg-server"),
                        help="command for the server, with any arguments (env AORG_SERVER_COMMAND)")
    parser.add_argument("--work-dir", type=Path, help="where to create the temporary directory")
    parser.add_argument("--timeout", type=float, default=60, help="seconds for one command or request")
    parser.add_argument("--step-timeout", type=float, default=5, help="seconds to wait for one scenario step")
    args = parser.parse_args(argv)

    root = args.templates_dir.resolve()
    folders = sorted(path.parent for path in root.glob("*/template.json")) if root.is_dir() else []
    incomplete = [p for p in root.iterdir() if p.is_dir() and p not in folders] if root.is_dir() else []
    if args.templates:
        folders = [f for f in folders if f.name in args.templates]
        incomplete = [root / name for name in args.templates if name not in {f.name for f in folders}]
    if not folders and not incomplete:
        print(f"No templates in {root}")
        return 1
    if args.work_dir:
        args.work_dir.mkdir(parents=True, exist_ok=True)

    failed = [folder.name for folder in incomplete]
    for folder in incomplete:
        print(f"[FAIL] {folder.name}: template.json: missing")
    try:
        schema = json.loads((root / "schema.json").read_text(encoding="utf-8"))
        aorg = split_command(args.aorg)
        with tempfile.TemporaryDirectory(prefix="aorg-templates-", dir=args.work_dir) as temporary:
            work = Path(temporary).resolve()
            with Server(split_command(args.aorg_server), work, args.timeout) as server:
                for folder in folders:
                    started = time.monotonic()
                    try:
                        status, detail = "PASS", check_template(folder, schema, aorg, server, work, args.timeout, args.step_timeout)
                    except (TemplateError, OSError) as error:
                        failed.append(folder.name)
                        status, detail = "FAIL", str(error).replace("\n", "\n       ")
                    print(f"[{status}] {folder.name}: {detail} ({time.monotonic() - started:.1f}s)", flush=True)
    except (TemplateError, OSError, ValueError) as error:
        print(f"[FAIL] {error}")
        return 1
    print(f"{len(folders) + len(incomplete) - len(failed)} passed, {len(failed)} failed")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
