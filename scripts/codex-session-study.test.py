#!/usr/bin/env python3
"""Exercise the offline receipt CLI using synthetic observations."""
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

CHECKER = Path(__file__).with_name("codex-session-study.py")


def receipt():
    steps = [
        ("baseline-a", "a", "accepted", 1, 1),
        ("baseline-b", "b", "accepted", 2, 1),
        ("refresh-a", "a", "accepted", 3, 1),
        ("peer-after-refresh", "b", "accepted", 2, 1),
        ("fresh-canary", "c", "accepted", 4, 1),
        ("cancel-login-a", "a", "cancelled-preserved", 3, 0),
        ("drain-a", "a", "settled", None, 0),
        ("revoke-a", "a", "provider-revoked", 3, 0),
        ("target-after-revoke", "a", "provider-denied", 3, 1),
        ("peer-after-revoke", "b", "accepted", 2, 1),
        ("cleanup", "all", "clean", None, 0),
    ]
    return {
        "schema": 1,
        "provider": "codex",
        "approval": {
            "owner_receipt": 1, "window_start": "2026-01-01T12:00:00Z",
            "window_end": "2026-01-01T12:30:00Z", "request_limit": 8,
        },
        "isolation": {"a_machine": 1, "b_machine": 2, "c_machine": 2,
                      "private_native_homes": True, "fresh_c": True},
        "steps": [
            {"stage": stage, "context": context, "utc": f"2026-01-01T12:{index:02}:00Z",
             "outcome": outcome, "generation": generation,
             "window": 1 if generation is not None else None, "requests": requests}
            for index, (stage, context, outcome, generation, requests) in enumerate(steps)
        ],
    }


class CodexSessionStudyTests(unittest.TestCase):
    def run_checker(self, data):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "receipt.json"
            path.write_text(data if isinstance(data, str) else json.dumps(data), encoding="utf-8")
            return subprocess.run([sys.executable, str(CHECKER), str(path)],
                                  capture_output=True, text=True, check=False, timeout=10)

    def assert_verdict(self, data, code, verdict):
        result = self.run_checker(data)
        self.assertEqual((code, verdict, ""), (result.returncode, result.stdout.strip(), result.stderr))

    def test_attested_candidate(self):
        self.assert_verdict(receipt(), 0, "candidate-native-sessions")

    def test_missing_approval_and_partial_evidence_keep_study_closed(self):
        data = receipt()
        data["steps"].pop()
        self.assert_verdict(data, 1, "incomplete")
        data.update(approval=None, isolation=None, steps=[])
        self.assert_verdict(data, 1, "awaiting-owner")
        data["steps"].append(receipt()["steps"][0])
        self.assertEqual(self.run_checker(data).returncode, 2)

    def test_lineage_and_isolation_are_required(self):
        cases = [
            (4, "window", 2, "account-window-mismatch"),
            (0, "generation", 3, "refresh-lineage-inconclusive"),
            (3, "generation", 5, "peer-lineage-inconclusive"),
            (1, "generation", 3, "host-lineage-inconclusive"),
            (4, "generation", 3, "fresh-canary-lineage-inconclusive"),
        ]
        for index, field, value, expected in cases:
            with self.subTest(expected=expected):
                data = receipt()
                data["steps"][index][field] = value
                self.assert_verdict(data, 1, expected)
        data = receipt()
        data["isolation"]["fresh_c"] = False
        self.assert_verdict(data, 1, "fresh-canary-isolation-inconclusive")

    def test_unsupported_canary_allows_cleanup_without_a_candidate(self):
        data = receipt()
        data["isolation"]["fresh_c"] = False
        data["steps"][4].update(outcome="unsupported", generation=None, window=None, requests=0)
        for step in data["steps"][5:-1]:
            step.update(outcome="skipped", generation=None, window=None, requests=0)
        self.assert_verdict(data, 1, "observed-no-go")

    def test_cancel_generation_change_local_signout_and_target_acceptance_keep_study_closed(self):
        for index, outcome in [(5, "cancelled-changed"), (7, "local-signout-only"), (8, "accepted")]:
            with self.subTest(outcome=outcome):
                data = receipt()
                change = data["steps"][index]
                change["outcome"] = outcome
                if outcome == "local-signout-only":
                    change.update(generation=None, window=None)
                self.assert_verdict(data, 1, "observed-no-go")

    def test_budget_chronology_order_and_receipt_fields_fail_closed(self):
        variants = [receipt() for _ in range(6)]
        variants[0]["approval"]["request_limit"] = 6
        variants[1]["steps"][3]["utc"] = "2026-01-01T12:01:59Z"
        variants[2]["steps"][4]["context"] = "b"
        variants[3]["steps"][2]["raw_output"] = "private string marker"
        variants[4]["steps"][2]["outcome"] = "private string marker"
        variants[5]["steps"][2]["requests"] = 0
        for data in variants:
            result = self.run_checker(data)
            self.assertEqual(result.returncode, 2)
            self.assertEqual(result.stdout, "")
            self.assertNotIn("private string marker", result.stderr)

    def test_duplicate_and_oversized_receipts_are_rejected(self):
        for data in ('{"schema":1,"schema":1}', " " * 16385):
            with self.subTest(length=len(data)):
                self.assertEqual(self.run_checker(data).returncode, 2)

    def test_late_cleanup_is_recordable_but_keeps_study_closed(self):
        data = receipt()
        data["steps"][-1]["utc"] = "2026-01-01T12:31:00Z"
        self.assert_verdict(data, 1, "observed-no-go")
        data["steps"][-2]["utc"] = "2026-01-01T12:31:00Z"
        self.assertEqual(self.run_checker(data).returncode, 2)


if __name__ == "__main__":
    unittest.main()
