"""Run Node's real test runner. Dotnet builds are stubbed only in the scratch-tree tests."""
from pathlib import Path
import re
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import check_desktop_safeguards as gate


class SafeguardTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        folder = tempfile.TemporaryDirectory()
        cls.addClassCleanup(folder.cleanup)
        cls.folder = Path(folder.name)
        cls.entry = cls.folder / "fixture.test.mjs"
        cls.reporter = gate.ROOT / "tests/desktop/safeguard-reporter.mjs"
        cls.name = gate.SAFEGUARDS[0][0]
        cls.identity = ("fixture.test.mjs", "fixture.test.mjs", "outer", "inner", "P1-06 fixture")

    def run_case(self, body, *, siblings="", pattern=r"P1-06\b"):
        self.entry.write_text(f"""
            import {{ test, describe, before }} from 'node:test';
            import assert from 'node:assert/strict';
            import {{ expectDenial, expectDraftRefusal, expectProposal, expectOneApproval, expectEventError }}
                from '{(self.reporter.parent / "safeguard-assertions.mjs").as_uri()}';
            describe('outer', () => describe('inner', () => {{
              {body}
              {siblings}
            }}));
        """, encoding="utf-8")
        return subprocess.run(["node", "--test", "--test-force-exit", "--test-timeout=90000",
                               f"--test-name-pattern={pattern}", f"--test-reporter={self.reporter}", str(self.entry)],
                              text=True, capture_output=True, check=False)

    def test_only_the_expected_assertion_after_a_healthy_nested_control_counts(self):
        control = self.run_case("test('P1-06 fixture', () => {});")
        identity = gate.find_control(gate.parse_results(control.stdout, control.returncode), self.entry.name, "P1-06")
        self.assertEqual(identity, self.identity)
        self.assertFalse(gate.detected(control, identity, self.name))
        mutant = self.run_case("test('P1-06 fixture', () => assert.equal(200, 403, 'approvals need the owner'));")
        self.assertTrue(gate.detected(mutant, identity, self.name))
        with self.assertRaisesRegex(gate.Inconclusive, "control failed"):
            gate.find_control(gate.parse_results(mutant.stdout, mutant.returncode), self.entry.name, "P1-06")

    def test_denial_requires_an_identified_outcome_even_with_a_matching_marker(self):
        draft = 'the environment is not readable'
        listed = 'only listed bindings are allowed'
        def classify(statement, marker):
            run = self.run_case(f"test('P1-06 fixture', () => {{ const tag = '{marker}'; {statement} }});")
            return gate.detected(run, self.identity, marker)

        for statement, marker in [
            ("assert.equal(500, 403, tag)", self.name),
            ("assert.deepEqual([503, 'unavailable'], [403, 'owner_required'], tag)", self.name),
            ("expectDenial(500, 403, tag)", self.name),
            ("expectDenial(404, 403, tag)", self.name),
            ("assert.match('unexpected error', /refused/, tag)", draft),
            ("expectDraftRefusal({isError:true, text:'offline'}, /refused/, tag)", draft),
            ("expectDraftRefusal({isError:true, text:'wrong'}, /refused/, tag, 'next check')", listed),
            ("expectDraftRefusal({isError:false}, /refused/, tag)", draft),
        ]:
            with self.subTest(statement=statement), self.assertRaises(gate.Inconclusive):
                classify(statement, marker)

        self.assertFalse(classify("expectDenial(403, 403, tag)", self.name))
        self.assertTrue(classify("expectDenial(200, 403, tag)", self.name))
        self.assertTrue(classify("expectDraftRefusal({data:{mode:'draft'}}, /refused/, tag)", draft))
        self.assertTrue(classify("expectDraftRefusal({isError:true,text:'next check'}, /refused/, tag, 'next check')", listed))

    def test_only_successful_operations_or_duplicate_applications_mark_a_regression(self):
        def classify(statement):
            body = f"test('P1-06 fixture', () => {{ const tag = '{self.name}'; {statement} }});"
            return gate.detected(self.run_case(body), self.identity, self.name)

        self.assertFalse(classify("expectOneApproval([200,403], 2, tag)"))
        self.assertFalse(classify("expectOneApproval([409,200], 2, tag)"))
        for statement in [
            "expectProposal(403, tag)", "expectProposal(404, tag)", "expectProposal(409, tag)",
            "expectOneApproval([500,500], 1, tag)", "expectOneApproval([0,0], 1, tag)",
            "expectOneApproval([409,409], 1, tag)", "expectOneApproval([200,500], 2, tag)",
            "expectOneApproval([200,409], 1, tag)",
            "expectEventError({error:{code:-32603}}, -32023, true, tag)",
            "expectEventError({resultType:'complete'}, -32602, false, tag)",
        ]:
            with self.subTest(statement=statement), self.assertRaises(gate.Inconclusive):
                classify(statement)
        for statement in [
            "expectProposal(200, tag)", "expectOneApproval([200,200], 3, tag)",
            "expectOneApproval([200,409], 3, tag)",
            "expectEventError({resultType:'complete'}, -32023, true, tag)",
        ]:
            with self.subTest(statement=statement):
                self.assertTrue(classify(statement))

    def test_real_timeout_is_inconclusive_even_if_the_output_contains_the_case_id(self):
        run = self.run_case("test('P1-06 fixture', {timeout: 50}, async () => await new Promise(r => setTimeout(r, 500)));")
        self.assertEqual(1, run.returncode)
        self.assertIn("testTimeoutFailure", run.stdout)
        with self.assertRaisesRegex(gate.Inconclusive, "cancelled or timed out"):
            gate.detected(run, self.identity, self.name)

    def test_other_failures_do_not_count(self):
        valid_failure = "test('P1-06 fixture', () => assert.fail('approvals need the owner'));"
        passing = "test('P1-06 fixture', () => {});"
        for body, siblings in [
            ("test('P1-06 fixture', () => assert.fail('unrelated assertion'));", ""),
            ("test('P1-06 fixture', () => { throw Error('approvals need the owner'); });", ""),
            ("before(() => { throw Error('setup'); });" + passing, ""),
            (passing, "test('P1-06 other', () => assert.fail('approvals need the owner'));"),
            (valid_failure, "test('P1-06 sibling', () => assert.fail('unrelated'));"),
            (valid_failure, "test.skip('P1-06 skipped', () => {});"),
            (valid_failure, passing),
            ("test.skip('P1-06 fixture', () => {});", ""),
            ("test('P1-06 other', () => assert.fail('approvals need the owner'));", ""),
            ("test('P1-07 fixture', () => {});", ""),
        ]:
            with self.subTest(body=body, siblings=siblings), self.assertRaises(gate.Inconclusive):
                gate.detected(self.run_case(body, siblings=siblings), self.identity, self.name)

    def test_malformed_stream_signal_duplicate_id_and_incomplete_summary(self):
        run = self.run_case("test('P1-06 fixture', () => assert.fail('approvals need the owner'));")
        lines = run.stdout.splitlines(keepends=True)
        for output, status in [
            (run.stdout, -9), (run.stdout, 0), ("✖", 1), ("{}", 1), ("", 1),
            ("".join(lines[:-1]), 1), ("".join(lines[1:]), 1), (lines[0] + run.stdout, 1),
            (run.stdout.replace('"failed":1', '"failed":0'), 1),
        ]:
            with self.subTest(output=output[:50], status=status), self.assertRaises(gate.Inconclusive):
                gate.parse_results(output, status)

    def test_ambiguous_or_skipped_control(self):
        for body in ["test.skip('P1-06 fixture', () => {});",
                     "test('P1-06 fixture', () => {}); test('P1-06 fixture', () => {});"]:
            run = self.run_case(body)
            with self.assertRaises(gate.Inconclusive):
                gate.find_control(gate.parse_results(run.stdout, run.returncode), self.entry.name, "P1-06")

    def test_scratch_source_is_restored_on_build_and_reporter_errors(self):
        item = gate.SAFEGUARDS[0]
        source = self.folder / item[1]
        source.parent.mkdir(parents=True, exist_ok=True)
        source.write_text(item[2], encoding="utf-8")

        def run(cmd, **kwargs):
            self.assertEqual(item[3], source.read_text(encoding="utf-8"))
            if cmd[0] == "dotnet":
                return subprocess.CompletedProcess(cmd, int(bad_build), "", "compiler error")
            return subprocess.CompletedProcess(cmd, 1, "{", "")

        for bad_build, reason in [(True, "build failed"), (False, "malformed")]:
            with patch.object(gate.subprocess, "run", side_effect=run), self.assertRaisesRegex(gate.Inconclusive, reason):
                gate.check(item, self.folder, self.identity)
            self.assertEqual(item[2], source.read_text(encoding="utf-8"))
        source.write_text("stale", encoding="utf-8")
        with self.assertRaisesRegex(gate.Inconclusive, "stale"):
            gate.check(item, self.folder, self.identity)

    def test_every_mutation_names_one_case_and_its_assertion(self):
        entries = gate.test_files(gate.SAFEGUARDS)
        for name, _, _, _, pattern, *_ in gate.SAFEGUARDS:
            entry = entries[pattern].replace("phase1.test.mjs", "phase1.cases.mjs")
            text = (gate.ROOT / "tests/desktop" / entry).read_text(encoding="utf-8")
            tests = re.split(r"(?m)^\s*test\(", text)[1:]
            matching = [t for t in tests if re.search(re.escape(pattern) + r"\b", t.splitlines()[0])]
            with self.subTest(name=name):
                self.assertEqual(len(matching), 1)
                # Some cases call a shared assertion helper, e.g. replayListener in E1-04.
                expected = gate.ASSERTIONS.get(name, name)
                self.assertIn(expected, text if name in gate.ASSERTIONS else matching[0])


if __name__ == "__main__":
    unittest.main()
