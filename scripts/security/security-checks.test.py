#!/usr/bin/env python3
"""Exercise the checks and the contract with Quality Studio's SARIF import."""

from copy import deepcopy
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch, Mock


def load(name):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(f"{name}.py"))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


checks = load("repository-posture")
quality = load("quality-posture")


class RepositoryPostureTests(unittest.TestCase):
    def test_detects_missing_disabled_and_overridden_rules(self):
        expected = checks.definitions(17)
        self.assertEqual([], checks.rules_drift(expected, deepcopy(expected)))
        for index, field, value in (
            (0, "enforcement", "disabled"),
            (0, "bypass_actors", expected[1]["bypass_actors"]),
            (1, "bypass_actors", [{"actor_id": 99, "actor_type": "Integration", "bypass_mode": "always"}]),
            (2, "rules", [{"type": "deletion"}]),
            (3, "conditions", {"ref_name": {"include": ["refs/tags/release/**/*"], "exclude": []}}),
        ):
            with self.subTest(index=index, field=field):
                observed = deepcopy(expected)
                observed[index][field] = value
                self.assertTrue(checks.rules_drift(expected, observed))
        self.assertIn("exactly one ruleset", checks.rules_drift(expected, expected[1:])[0])
        observed = deepcopy(expected)
        del observed[1]["bypass_actors"]
        self.assertEqual(["studio-branch-publication: GitHub did not disclose bypass actors"],
                         checks.rules_drift(expected, observed))

    def test_headers_require_values_that_apply_the_browser_policies(self):
        headers = {
            "Strict-Transport-Security": "max-age=31536000; includeSubDomains",
            "X-Content-Type-Options": "nosniff",
            "Referrer-Policy": "same-origin",
            "Content-Security-Policy": "default-src 'self'; frame-ancestors 'none'",
            "Permissions-Policy": "camera=(), microphone=(), geolocation=()",
        }
        self.assertEqual([], checks.inspect_headers(headers))
        for microphone, accepted in (("(self)", True), ("*", False), ('(self "https://other.invalid")', False)):
            permissions = f"camera=(), microphone={microphone}, geolocation=()"
            self.assertEqual(accepted, not checks.inspect_headers({**headers, "Permissions-Policy": permissions}), microphone)
        for header in headers:
            self.assertTrue(checks.inspect_headers({**headers, header: ""}), header)

    def test_tls_failure_reports_both_checks(self):
        with patch.object(checks.http.client, "HTTPSConnection") as connector:
            connector.return_value.connect.side_effect = checks.ssl.SSLCertVerificationError()
            headers, tls = checks.inspect_url("https://studio.example.invalid")
            self.assertTrue(headers and tls)
            self.assertEqual(checks.ssl.TLSVersion.TLSv1_2, connector.call_args.kwargs["context"].minimum_version)


class QualityPostureTests(unittest.TestCase):
    identity = {"commit": "d" * 40, "ref": "refs/tags/v1.0.0", "runId": "123", "runAttempt": "1"}

    def test_quality_studio_must_attest_to_the_exact_import(self):
        with tempfile.TemporaryDirectory() as temporary:
            checkout = Path(temporary) / "checkout"
            (checkout / ".git").mkdir(parents=True)
            folder = Path(temporary) / "artifacts"
            folder.mkdir()
            (folder / "repository-pins.json").write_text(json.dumps({
                "sensor": "repository-pins", "status": "fail", "findings": ["workflow uses a tag"],
            }))
            posture = quality.build_report(folder, self.identity)
            self.assertEqual("fail", posture["sensors"][0]["status"])
            sarif = json.loads((folder / quality.REPORT).read_text())
            self.assertEqual("2.1.0", sarif["version"])
            self.assertEqual("repository-pins", sarif["runs"][0]["results"][0]["ruleId"])
            scan = Mock(return_value={"available": True, "provenance": {
                "toolVersions": {quality.PRODUCER: quality.subject(posture)}}})
            with patch.object(quality, "synchronize_checkout") as synchronize:
                quality.publish(folder, checkout, {**self.identity, "runAttempt": "2"}, scan)
                synchronize.assert_called_once_with(checkout, self.identity["commit"])
                self.assertEqual(sarif, json.loads((checkout / ".quality/security" / quality.REPORT).read_text()))
                with self.assertRaisesRegex(ValueError, "does not belong"):
                    quality.publish(folder, checkout, {**self.identity, "runId": "125"}, scan)
                scan.assert_called_once()
                scan.return_value["provenance"]["toolVersions"].clear()
                with self.assertRaisesRegex(ValueError, "did not confirm"):
                    quality.publish(folder, checkout, self.identity, scan)

    def test_scan_uses_the_registered_sarif_mutation(self):
        with patch.object(quality.http.client, "HTTPSConnection") as factory:
            connection = factory.return_value
            response = connection.getresponse.return_value
            response.status = 200
            response.read.return_value = b'{"available":true}'
            token = "fixture-" + "".join(str(number) for number in range(8))
            self.assertTrue(quality.trigger_scan("https://quality.example.invalid", "project id", "publisher", token)["available"])
            connection.request.assert_called_once_with(
                "POST", "/api/repos/project%20id/sensors/sarif/scan",
                headers={"Authorization": f"Bearer {token}", "X-Client-Id": "publisher"},
            )


if __name__ == "__main__":
    unittest.main()
