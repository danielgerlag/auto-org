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
            import {{ spawn }} from 'node:child_process';
            import {{ checkResponse, expectCountedSpend, expectDenial, expectDraftRefusal, expectProposal, expectOneApproval, expectEventError,
                      expectPendingWrite, expectNoReplayedDecision, expectOneOffer, expectStdioExit, expectIntactOutput, expectStreamLimit }}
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

    def classify(self, marker, statement):
        body = f"test('P1-06 fixture', async t => {{ const tag = {marker!r}; {statement} }});"
        return gate.detected(self.run_case(body), self.identity, marker)

    def test_setup_or_metadata_failures_do_not_prove_a_desktop_regression(self):
        for marker, incidental in (
            ("a reset discards what was waiting", "assert.equal(1, 0, tag)"),
            ("running a program needs the owner", "assert.equal(undefined, 'consent_required', tag)"),
            ("whoever answers proves to be the host", "assert.notEqual(1234, 1234, tag)"),
            ("a proof is good for one port", "assert.equal(1234, 5678, tag)"),
            ("the owner reads the consent page unmasked", "assert.ok(false, tag)"),
            ("an approval is carried out once", "assert.equal(0, 1, tag)"),
            ("resources leave connections for events", "assert.equal(19, 20, tag)"),
            ("a program with a secret is the one that was connected", "assert.equal(true, false, tag)"),
        ):
            with self.subTest(marker=marker):
                with self.assertRaises(gate.Inconclusive):
                    self.classify(marker, incidental)
                self.assertTrue(self.classify(marker, "assert.fail(tag)"))

    def test_spending_needs_billable_requests_and_a_valid_meter(self):
        marker = "spending is counted"
        setup = """
            const reply = (todayUsd, dailyUsd = 1.9) =>
              ({status:200, json:{spending:[{orgId:'desk',status:{todayUsd,dailyUsd}}]}});
        """
        for failure in [
            "assert.ok(false, tag + ': $0.1 in 1 calls')",
            "expectCountedSpend(reply(0), 0, 0, tag)",
            "expectCountedSpend(reply(0), 1, 0.1, tag)",
            "expectCountedSpend(reply(0.1), 1, 0.1, tag)",
            "expectCountedSpend(reply(0), 2, 0, tag)",
            "expectCountedSpend(reply(undefined), 2, 0.2, tag)",
            "expectCountedSpend(reply(0, 2), 2, 0.2, tag)",
            "expectCountedSpend({status:500}, 2, 0.2, tag)",
        ]:
            with self.subTest(failure=failure), self.assertRaises(gate.Inconclusive):
                self.classify(marker, setup + failure)
        self.assertFalse(self.classify(marker, setup + "expectCountedSpend(reply(0.2), 2, 0.2, tag)"))
        self.assertTrue(self.classify(marker, setup + "expectCountedSpend(reply(0), 2, 0.2, tag)"))
        self.assertTrue(self.classify(marker, setup + "expectCountedSpend(reply(2), 20, 2, tag)"))

    def test_stream_limit_requires_all_initial_streams_to_stay_open(self):
        marker = "a person's open streams are limited"
        setup = """
            const active = () => ({ended:null, of: kind => kind === 'active' ? [{}] : []});
            const closed = code => ({ended:{error:{code}}, of: () => []});
            const open = Array.from({length:32}, active);
        """
        for failure in [
            "open.pop(); await expectStreamLimit(open, active, tag)",
            "open[4] = closed(-32603); await expectStreamLimit(open, active, tag)",
            "open[4].of = () => []; await expectStreamLimit(open, active, tag)",
            "await expectStreamLimit(open, () => {open[4].ended = {}; return active()}, tag)",
            "await expectStreamLimit(open, () => closed(-32603), tag)",
            "await expectStreamLimit(open, () => ({...active(), ended:{error:{code:-32603}}}), tag)",
        ]:
            with self.subTest(failure=failure), self.assertRaises(gate.Inconclusive):
                self.classify(marker, setup + failure)
        self.assertFalse(self.classify(marker, setup + "await expectStreamLimit(open, () => closed(-32025), tag)"))
        self.assertTrue(self.classify(marker, setup + "await expectStreamLimit(open, active, tag)"))

    def test_only_a_still_running_child_marks_a_shutdown_regression(self):
        def shutdown(action, *, timeout=5000):
            return f"""
                const child = spawn(process.execPath, ['-e',
                  "process.stdin.resume(); process.stdin.on('end', () => {{ {action} }});"]);
                t.after(() => child.kill());
                await expectStdioExit(child, {timeout}, tag);
            """
        for marker in ["a program whose app is gone ends", "a stream ends with its app"]:
            with self.subTest(marker=marker):
                self.assertFalse(self.classify(marker, shutdown("process.exit(0)")))
                self.assertTrue(self.classify(marker, shutdown("setInterval(() => {}, 500)", timeout=200)))
                for statement in [
                    shutdown("process.exit(7)"), shutdown("process.kill(process.pid, 'SIGTERM')"),
                    "assert.equal(1, 0, tag)", "assert.equal(null, 0, tag)",
                ]:
                    with self.subTest(statement=statement), self.assertRaises(gate.Inconclusive):
                        self.classify(marker, statement)

    def test_only_observed_corruption_marks_a_damaged_stream(self):
        marker = "a stopped stream doesn't garble the others"
        child = "const child = {pid: process.pid, killed: false, exitCode: null, signalCode: null};"
        self.assertFalse(self.classify(marker, child + "expectIntactOutput({child, problems:[]}, [], tag)"))
        self.assertTrue(self.classify(marker, child + "expectIntactOutput({child, problems:['partial']}, undefined, tag)"))
        for statement in [
            "expectIntactOutput({child, problems:[]}, undefined, tag)",
            "child.exitCode = 1; expectIntactOutput({child, problems:['partial']}, undefined, tag)",
            "child.signalCode = 'SIGTERM'; expectIntactOutput({child, problems:['partial']}, [], tag)",
            "assert.deepEqual(['nothing came'], ['echo.Said'], tag)",
        ]:
            with self.subTest(statement=statement), self.assertRaises(gate.Inconclusive):
                self.classify(marker, child + statement)

    def test_hosted_failures_are_not_mutation_evidence(self):
        identity = "ids lead only into the caller's own part"
        lock = "an approval holds the connections on every replica"
        replay = "a decision has one name on every replica"
        offer = "one offer arrives at a time"
        setup = """
            const failed = {status:500,json:{error:'offline'}};
            const tasks = {status:200,json:{pending:[{taskId:'old'}],tasks:[]}};
            const won = {data:{phase:'offered',approvalUrl:'one'}};
            const conflict = {isError:true,text:'A different organization was already sent under this transfer.'};
        """
        for marker, statement in [
            (identity, "checkResponse(failed); assert.fail(tag)"),
            (identity, "assert.equal('500 offline', '404 missing', tag)"),
            (lock, "expectPendingWrite(failed, tag)"), (lock, "assert.equal(failed, undefined, tag)"),
            (replay, "expectNoReplayedDecision(tasks, failed, 'old', tag)"),
            (replay, "expectNoReplayedDecision(failed, tasks, 'old', tag)"),
            (replay, "expectNoReplayedDecision(tasks, {status:200,json:{}}, 'old', tag)"),
            (replay, "assert.deepEqual(failed.json.tasks, [], tag)"),
            (offer, "expectOneOffer([won, {isError:true,text:'HTTP 500'}], [], tag)"),
            (offer, "expectOneOffer([won, {data:{}}], [], tag)"),
            (offer, "expectOneOffer(Array(8).fill(conflict), [], tag)"),
            (offer, "expectOneOffer([won, ...Array(7).fill(conflict)], [{}], tag)"),
            (offer, "expectOneOffer([won, won], [], tag)"),
            (offer, "assert.deepEqual([0,1,1], [1,1,1], tag)"),
        ]:
            with self.subTest(statement=statement), self.assertRaises(gate.Inconclusive):
                self.classify(marker, setup + statement)

        for marker, control, mutation in [
            (identity, "checkResponse({status:404})", "checkResponse({status:200}); assert.fail(tag)"),
            (lock, "expectPendingWrite(undefined, tag)", "expectPendingWrite({status:200}, tag)"),
            (replay, "expectNoReplayedDecision(tasks, tasks, 'old', tag)",
             "expectNoReplayedDecision(tasks, tasks, 'other', tag)"),
            (offer, "expectOneOffer([won, won, conflict], [{}], tag)",
             "expectOneOffer([won, won, won], [{}], tag)"),
            (offer, "expectOneOffer([won, won], [{}], tag)",
             "expectOneOffer([won, {data:{phase:'offered',approvalUrl:'two'}}], [{}], tag)"),
            (offer, "expectOneOffer([won, won], [{}], tag)",
             "expectOneOffer([won, won], [{},{}], tag)"),
        ]:
            with self.subTest(marker=marker):
                self.assertFalse(self.classify(marker, setup + control))
                self.assertTrue(self.classify(marker, setup + mutation))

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

    def test_unmodified_controls_share_a_run_and_all_must_pass(self):
        cases = {"P1-06": self.entry.name, "P1-07": self.entry.name}

        def control(entry, pattern, exe):
            self.assertEqual(entry, self.entry.name)
            return self.run_case(
                "test('P1-06 fixture', () => {}); test('P1-06b unrelated', () => assert.fail());",
                siblings=second, pattern=pattern,
            )

        second = "test('P1-07 other', () => {});"
        with patch.object(gate, "run_node", side_effect=control) as runner:
            identities = gate.run_controls(cases, self.folder / "server")
            self.assertEqual(runner.call_count, 1)
            self.assertEqual(identities["P1-06"], self.identity)
            self.assertEqual(identities["P1-07"][-1], "P1-07 other")

        for second in ("", "test.skip('P1-07 other', () => {});", "test('P1-07 other', () => assert.fail());"):
            with self.subTest(second=second), patch.object(gate, "run_node", side_effect=control):
                with self.assertRaises(gate.Inconclusive):
                    gate.run_controls(cases, self.folder / "server")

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

    def test_every_mutation_matches_current_source(self):
        for name, file, original, broken, _, *more in gate.SAFEGUARDS:
            with self.subTest(name=name, file=file):
                source = (gate.ROOT / file).read_text(encoding="utf-8")
                for old, new in [(original, broken), *more]:
                    self.assertEqual(source.count(old), 1)
                    self.assertNotEqual(old, new)
                    source = source.replace(old, new)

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
