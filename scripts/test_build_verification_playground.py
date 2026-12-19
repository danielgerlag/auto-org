import unittest
from pathlib import Path

from build_verification_playground import Cli, changed_lines, probe_spec


SPEC = """org Demo version "1.0.0"

verify Safety {
  bounds { Id: {"A"} amount: {1, 2} }
  input Client: Pay -> Desk

  for Desk {
    invariant Kept: paid <= 2
  }
  for Other {
    invariant Untouched: x >= 0
  }
}
"""


class ProbeSpecTests(unittest.TestCase):
    def test_replaces_only_the_target_actor_properties_and_keeps_bounds(self):
        probed = probe_spec(SPEC, "Safety", "Desk", "paid == 2")
        self.assertIn("verify PlaygroundProbe {", probed)
        self.assertIn('bounds { Id: {"A"} amount: {1, 2} }', probed)
        self.assertIn("invariant Probe: !(paid == 2)", probed)
        self.assertNotIn("Kept", probed)
        self.assertIn("invariant Untouched: x >= 0", probed)
        self.assertEqual(probed.count("{"), probed.count("}"))

    def test_missing_blocks_are_reported(self):
        with self.assertRaises(ValueError):
            probe_spec(SPEC, "Missing", "Desk", "true")
        with self.assertRaises(ValueError):
            probe_spec(SPEC, "Safety", "Nobody", "true")


class NormalizeTests(unittest.TestCase):
    def test_strips_machine_specific_paths_and_timings(self):
        work = Path("/tmp/aorg-playground-x1")
        text = (f"[MODEL]  S: PASS (states=3, transitions=4, 12ms)\r\n"
                f"  counterexample in {work}/raise-limit/verify/refund.aorg:49\n"
                "[OK]     Verification completed. (489ms)   \n"
                "rolled back (envelope=agt_abc123)")
        self.assertEqual(Cli([], work).normalize(text),
                         "[MODEL]  S: PASS (states=3, transitions=4)\n"
                         "  counterexample in refund.aorg:49\n"
                         "[OK]     Verification completed.\n"
                         "rolled back (envelope=…)")


class ChangedLinesTests(unittest.TestCase):
    def test_reports_edited_lines_in_the_edited_source(self):
        self.assertEqual(changed_lines("a\nb\nc\nd", "a\nB\nd"), [2])


if __name__ == "__main__":
    unittest.main()
