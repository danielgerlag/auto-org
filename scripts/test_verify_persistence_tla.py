import unittest

from verify_persistence_tla import require_result


class TlcResultTests(unittest.TestCase):
    counts = "25 states generated, 12 distinct states found, 0 states left on queue."
    success = "Model checking completed. No error has been found.\n" + counts

    def test_requires_real_success_and_nonempty_exploration(self):
        self.assertEqual(12, require_result(self.success, 0, None, False))
        for output, code in [(self.success, 1), (self.counts, 0),
                             ("Model checking completed. No error has been found.", 0),
                             (self.success.replace("12 distinct", "0 distinct"), 0)]:
            with self.subTest(output=output, code=code), self.assertRaises(RuntimeError):
                require_result(output, code, None, False)

    def test_requires_the_named_violation_and_a_trace(self):
        output = "Error: Invariant NoBatchLost is violated.\nThe behavior up to this point is:\n" + self.counts
        self.assertEqual(12, require_result(output, 12, "NoBatchLost", False))
        for text, code in [(output, 0), (output.replace("NoBatchLost", "TypeOK"), 12),
                           (output.replace("The behavior up to this point is:", ""), 12),
                           (self.success, 0)]:
            with self.subTest(text=text, code=code), self.assertRaises(RuntimeError):
                require_result(text, code, "NoBatchLost", False)

    def test_accepts_temporal_counterexample_but_not_parse_errors(self):
        output = "Error: Temporal properties were violated.\nThe following behavior constitutes a counter-example:\n" + self.counts
        self.assertEqual(12, require_result(output, 13, "EventuallyDone", True))
        named = output.replace("Temporal properties were violated", "Temporal property EventuallyDone was violated")
        self.assertEqual(12, require_result(named, 13, "EventuallyDone", True))
        with self.assertRaises(RuntimeError):
            require_result(named.replace("EventuallyDone", "OtherProperty"), 13, "EventuallyDone", True)
        with self.assertRaises(RuntimeError):
            require_result("Error: Parsing failed", 1, "EventuallyDone", True)


if __name__ == "__main__":
    unittest.main()
