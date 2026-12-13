import http.client
from pathlib import Path
import tempfile
import unittest
from unittest.mock import MagicMock, patch
import urllib.error

from verify_persistence import require_executed_report, wait_for_azurite


class AzuriteReadinessTests(unittest.TestCase):
    def test_retries_startup_transport_failures(self) -> None:
        for error in (http.client.RemoteDisconnected("starting"), ConnectionResetError("starting"),
                      TimeoutError("starting"), urllib.error.URLError("starting")):
            with self.subTest(error=type(error).__name__), \
                    patch("verify_persistence.urllib.request.urlopen", side_effect=[error, MagicMock()]) as request, \
                    patch("verify_persistence.time.sleep") as sleep:
                wait_for_azurite(12345)
                self.assertEqual(2, request.call_count)
                sleep.assert_called_once()

    def test_transport_failures_do_not_extend_readiness_deadline(self) -> None:
        with patch("verify_persistence.time.monotonic", side_effect=[0, 0, 60]), \
                patch("verify_persistence.time.sleep"), \
                patch("verify_persistence.urllib.request.urlopen",
                      side_effect=http.client.RemoteDisconnected("starting")):
            with self.assertRaisesRegex(RuntimeError, "did not become responsive"):
                wait_for_azurite(12345)


class RequiredProviderReportTests(unittest.TestCase):
    def report(self, content: str, kind: str) -> int:
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "results.xml"
            path.write_text(content, encoding="utf-8")
            return require_executed_report(path, kind)

    def test_dotnet_requires_executed_passing_cases(self) -> None:
        self.assertEqual(2, self.report(
            '<TestRun xmlns="urn:trx"><ResultSummary>'
            '<Counters total="2" executed="2" passed="2"/>'
            '</ResultSummary></TestRun>', "dotnet"))
        for counters in (
            'total="0" executed="0" passed="0"',
            'total="2" executed="1" passed="1"',
            'total="2" executed="2" passed="1"',
        ):
            with self.subTest(counters=counters), self.assertRaises(RuntimeError):
                self.report(f"<TestRun><ResultSummary><Counters {counters}/></ResultSummary></TestRun>", "dotnet")

    def test_python_rejects_skipped_failed_or_missing_cases(self) -> None:
        for body in ("", "<testcase><skipped/></testcase>",
                     "<testcase><failure/></testcase>", "<testcase><error/></testcase>"):
            with self.subTest(body=body), self.assertRaises(RuntimeError):
                self.report(f"<testsuites><testsuite>{body}</testsuite></testsuites>", "python")

    def test_python_counts_nested_suites_without_double_counting(self) -> None:
        self.assertEqual(2, self.report(
            '<testsuites><testsuite><testcase name="first"/>'
            '<testsuite><testcase name="second"/></testsuite>'
            '</testsuite></testsuites>', "python"))


if __name__ == "__main__":
    unittest.main()
