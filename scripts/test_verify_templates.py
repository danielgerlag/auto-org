import contextlib
import io
import json
import os
from pathlib import Path
import shutil
import tempfile
import unittest

import verify_templates


ORG = """org Door version "1.0.0"

msg Knock(visit_id: Id)
msg Opened(visit_id: Id)
msg Refused(visit_id: Id)

role Host sla 1h timeout expire
approval LetIn(visit_id: Id) { prompt "Open the door?" }
irreversible tool Lock { open(visit_id: Id) -> Str }

actor Door[visit_id: Id] {
  state { asked = false closed = false }
  on Knock from Visitor {
    require !asked
    asked = true
    assign LetIn(visit_id) -> Host for Lock.open(visit_id)
  }
  on answer: LetIn from Host {
    require !closed
    closed = true
    if answer.approved {
      call Lock.open(visit_id)
      emit Opened(visit_id) -> External
    } else {
      emit Refused(visit_id) -> External
    }
  }
}

verify Safe {
  input Visitor: Knock -> Door
  effect Lock.open from Door { invariant HostSaysYes: approved_by(Host) }
}
"""
KNOCK = {"sender": "Visitor", "message": "Knock", "target": "Door", "payload": {"visit_id": "V1"}}


def scenario(path: str, approved: bool, output: str, calls: list[str]) -> dict:
    return {"name": path, "path": path, "irreversibleCalls": calls, "steps": [
        {"send": KNOCK},
        {"expectTask": {"role": "Host", "task": "LetIn", "context": {"visit_id": "V1"}}},
        {"respond": {"role": "Host", "task": "LetIn", "response": {"approved": approved}}},
        {"expectOutput": {"message": output, "fields": {"visit_id": "V1"}}},
    ]}


class VerifyTemplatesTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory(dir=os.environ.get("AORG_TEST_WORK_DIR"))
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name).resolve()
        self.org = ORG
        self.template = {
            "schemaVersion": 1, "id": "door", "title": "Door", "description": "Asks before opening.",
            "whenToUse": ["open the door"], "needsModel": False, "start": KNOCK,
            "tools": [{"name": "Lock", "purpose": "Opens the door.", "irreversible": True}],
            "roles": [{"name": "Host", "decides": "Whether to open."}],
        }
        self.happy = scenario("happy", True, "Opened", ["Lock.open"])
        self.refusal = scenario("refusal", False, "Refused", [])

    def edit_org(self, old: str, new: str) -> None:
        self.assertIn(old, self.org)
        self.org = self.org.replace(old, new)

    def check(self) -> tuple[int, str]:
        folder = self.root / "templates" / "door"
        folder.mkdir(parents=True)
        shutil.copy(verify_templates.ROOT / "templates" / "schema.json", folder.parent)
        (folder / "org.aorg").write_text(self.org, encoding="utf-8")
        (folder / "template.json").write_text(json.dumps(self.template), encoding="utf-8")
        (folder / "scenario.json").write_text(
            json.dumps({"schemaVersion": 1, "scenarios": [self.happy, self.refusal]}), encoding="utf-8")
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            code = verify_templates.main(["--templates-dir", str(folder.parent), "--work-dir", str(self.root / "work"),
                                          "--step-timeout", "1"])
        return code, output.getvalue()

    def assert_fails(self, *expected: str) -> None:
        code, output = self.check()
        self.assertEqual(1, code, output)
        for text in expected:
            self.assertIn(text, output)

    def test_valid_template_runs(self):
        code, output = self.check()
        self.assertEqual(0, code, output)
        self.assertIn("2 scenario(s) ran", output)

    def test_wrong_output_expectation(self):
        self.happy["steps"][-1]["expectOutput"]["fields"] = {"visit_id": "V2"}
        self.assert_fails("no Opened with {'visit_id': 'V2'}", "Opened(visit_id=V1)")

    def test_irreversible_call_after_a_refusal(self):
        self.edit_org("    } else {\n", "    } else {\n      call Lock.open(visit_id)\n")
        self.edit_org("approved_by(Host)", "approved_by(Host) || state.closed")
        self.assert_fails("expected irreversible calls [], got ['Lock.open']")

    def test_unanswered_task(self):
        self.refusal["steps"].append({"send": {**KNOCK, "payload": {"visit_id": "V2"}}})
        self.assert_fails("ended with unanswered tasks")

    def test_unverified_route(self):
        self.edit_org("msg Opened", "msg Ring(visit_id: Id)\nmsg Opened")
        self.edit_org("  on answer:", "  on Ring from Neighbour { require asked closed = true }\n  on answer:")
        self.happy["steps"][0]["send"] = {**KNOCK, "sender": "Neighbour", "message": "Ring"}
        self.assert_fails("org.aorg: `Neighbour: Ring -> Door` is not an `input`",
                          "step 1 (send): `Neighbour: Ring -> Door`")

    def test_failing_verify(self):
        self.edit_org("if answer.approved {", "if true {")
        self.assert_fails("aorg verify failed", "VIOLATION: [EffectViolation] HostSaysYes")

    def test_missing_approval_rule(self):
        self.edit_org("invariant HostSaysYes: approved_by(Host)", "at_most_once Once by visit_id")
        self.assert_fails("no verify block proves who approves Lock.open")

    def test_metadata_mismatches(self):
        self.template["roles"][0]["name"] = "Guest"
        self.template["tools"][0]["irreversible"] = False
        self.assert_fails("roles ['Guest'] do not match", "tools {'Lock': False} do not match")

    def test_unknown_field(self):
        self.template["colour"] = "red"
        self.assert_fails("template.json: unknown field 'colour'")


if __name__ == "__main__":
    unittest.main()
