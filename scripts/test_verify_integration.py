"""Offline cross-SDK regression. A loopback pass cannot certify the live profile."""
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from verify_integration import MODEL, TOOL, ContractError, Gateway, main, verify


def fixture(body):
    first = json.loads(body)["tool_choice"] == "required"
    message = dict(role="assistant", content="private reply")
    if first:
        message.update(content=None, tool_calls=[dict(id="call1", type="function", function=dict(
            name=TOOL, arguments='{"reply":"private reply"}'))])
    return dict(id="chatcmpl-1", object="chat.completion", created=1, model=MODEL,
                choices=[dict(index=0, message=message, finish_reason="tool_calls" if first else "stop")],
                usage=dict(prompt_tokens=30, completion_tokens=10, total_tokens=40))


class IntegrationTests(unittest.TestCase):
    def test_both_hosts(self):
        with tempfile.TemporaryDirectory() as tmp:
            directory = Path(tmp) / "report"
            self.assertEqual(verify(directory, os.getenv("AUTOORG_LIVE_CONFIG", "Debug"), fixture), "PASS MAF LangGraph")
            text = (directory / "integration.json").read_text()
            self.assertNotIn("private reply", text)
            report = json.loads(text)
            self.assertTrue(report["cleanup"])
            self.assertEqual(set(report["hosts"]), {"maf", "langgraph"})
            for row in report["hosts"].values():
                self.assertEqual(row["status"], "passed")
                self.assertTrue(row["restart"] and row["budgetDenied"])
                self.assertEqual(row["tool"], TOOL)
                self.assertAlmostEqual(row["costUsd"], 0.000021)

    def test_failure_cleans_up_and_redacts(self):
        def fail(host, root, *_):
            (root / f"{host}.stage").write_text("L3")
            (root / host).write_text("private data")
            raise ContractError("private data")
        with tempfile.TemporaryDirectory() as tmp, patch("verify_integration.run_host", side_effect=fail) as run:
            directory = Path(tmp) / "report"
            self.assertEqual(verify(directory, os.getenv("AUTOORG_LIVE_CONFIG", "Debug"), fixture), "CONTRACT L3")
            self.assertFalse(run.call_args.args[1].exists())
            text = (directory / "integration.json").read_text()
            self.assertNotIn("private data", text)
            self.assertTrue(json.loads(text)["cleanup"])

    def test_no_implicit_calls(self):
        with patch.dict(os.environ, {}, clear=True), patch("verify_integration.verify") as run:
            self.assertEqual(main(Path("unused")), 2)
            run.assert_not_called()

    def test_reject_extra_tool_and_false_accounting(self):
        gate = Gateway(fixture)
        with self.assertRaises(ContractError):
            gate.respond(dict(model=MODEL, messages=[], tools=[{"function": {"name": "other"}}]))
        gate.inputs = gate.outputs = gate.calls = gate.faults = 1
        with self.assertRaises(ContractError):
            gate.check(dict(input=1, output=1, tokens=2, cost=0, charged=0))


if __name__ == "__main__":
    unittest.main()
