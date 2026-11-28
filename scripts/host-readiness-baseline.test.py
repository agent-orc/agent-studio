import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

SCRIPT = Path(__file__).with_name("host-readiness-baseline.py")
AT = "2026-11-28T11:50:00Z"


def capture(kind, data, profile="task-server-a", scope="deployment", **metadata):
    return {"kind": kind, "data": data, "profile": profile, "scope": scope,
            "release": "1.2.3", "capturedAt": AT, **metadata}


class HostReadinessBaselineTests(unittest.TestCase):
    def run_export(self, data, **kwargs):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "capture.json"
            path.write_text(json.dumps(data), encoding="utf-8")
            return subprocess.run([sys.executable, SCRIPT, path], capture_output=True, text=True, **kwargs)

    def export(self, *captures):
        result = self.run_export(captures)
        self.assertEqual(0, result.returncode, result.stderr)
        return json.loads(result.stdout)

    def test_supplied_only_and_local_capture_never_count_as_deployed(self):
        report = self.export(capture("phase-samples", [{"sampleId": "build", "concurrency": 1}],
                                     "worktree", "isolated-worktree"))
        self.assertEqual(["P1", "P2", "card-brief"], [row["id"] for row in report["supplied"]["facts"]])
        self.assertEqual(1, report["observations"][0]["facts"][0]["concurrency"])
        self.assertIn("phase-samples", report["deploymentSourcesWithoutCapture"])

    def test_utc_z_and_numeric_offsets_normalize_to_same_instant(self):
        report = self.export(capture("phase-samples", [{
            "queuedAt": AT,
            "startedAt": "2026-11-28T12:50:00+01:00",
            "finishedAt": "2026-11-28T11:50:00",
        }]))
        observation = report["observations"][0]
        sample = observation["facts"][0]
        utc = "2026-11-28T11:50:00+00:00"
        self.assertEqual(utc, observation["capturedAt"])
        self.assertEqual(utc, sample["queuedAt"])
        self.assertEqual(utc, sample["startedAt"])
        self.assertIsNone(sample["finishedAt"])

    def test_role_topology_conflict_and_inventory_scope(self):
        rows = [{
            "runnerId": "review-1", "hostId": "registration-group", "instanceId": "active",
            "capabilities": [{"key": "executor:review", "isFresh": False}],
            "runtimeCapacity": {"version": 5, "allocationVersion": 3},
            "runtimeCapacityAppliedVersion": 2,
            "telemetry": {"placement": {"kind": "container", "parentMachineId": "guest",
                                        "ancestors": [{"id": "metal", "kind": "physical"},
                                                      {"id": "guest", "kind": "vm"}]}},
            "containers": [{"id": "abc", "name": "same-name"}, {"id": "def", "name": "same-name"}],
        }, {
            "runnerId": "gate-1", "hostId": "registration-group",
            "capabilities": [{"key": "gate-executor"}],
            "telemetry": {"placement": {"kind": "container", "parentMachineId": "guest",
                                        "ancestors": [{"id": "guest", "kind": "vm"}]}},
        }]
        declarations = [
            {"subjectProfile": "other", "subjectCaptureId": "snapshot", "runnerId": "review-1",
             "instanceId": "active", "containerId": "def", "containerInventory": "containers",
             "physicalMachineId": "wrong"},
            {"subjectProfile": "task-server-a", "subjectCaptureId": "snapshot", "runnerId": "review-1",
             "instanceId": "active", "containerId": "abc", "containerInventory": "containers",
             "physicalMachineId": "metal"},
            {"subjectProfile": "task-server-a", "subjectCaptureId": "snapshot", "runnerId": "review-1",
             "instanceId": "old", "physicalMachineId": "wrong"},
        ]
        args = [capture("task-server-roles", rows, captureId="snapshot"),
                capture("role-profile", declarations, "owner-a")]
        report = self.export(*args)
        review, gate = report["observations"][0]["facts"]
        self.assertEqual("metal", review["physicalMapping"]["physicalMachineId"])
        self.assertEqual("guest", review["topology"]["parentMachineId"])
        self.assertEqual("unresolved", gate["physicalMapping"]["status"])
        self.assertEqual(["gate"], gate["advertisedRoles"])
        self.assertEqual("metal", review["containers"][0]["physicalMapping"]["physicalMachineId"])
        self.assertEqual("unresolved", review["containers"][1]["physicalMapping"]["status"])
        self.assertEqual(3, review["desiredCapacity"]["allocationVersion"])
        self.assertEqual(2, review["runtimeCapacityAppliedVersion"])
        self.assertFalse(review["readiness"][0]["isFresh"])

        declarations.append({"subjectProfile": "task-server-a", "subjectCaptureId": "snapshot", "runnerId": "review-1",
                             "instanceId": "active", "physicalMachineId": "other-metal"})
        mapping = self.export(*args)["observations"][0]["facts"][0]["physicalMapping"]
        self.assertEqual("conflicting", mapping["status"])
        self.assertIsNone(mapping["physicalMachineId"])

    def test_conflicting_reported_ancestors_survive_receipt_join(self):
        role = {"runnerId": "review-1", "instanceId": "active", "telemetry": {"placement": {
            "kind": "container", "ancestors": [
                {"id": "metal-b", "kind": "physical"},
                {"id": "metal-a", "kind": "physical"},
                {"id": "guest", "kind": "vm"},
            ],
        }}}
        receipt = {"subjectProfile": "task-server-a", "subjectCaptureId": "snapshot", "runnerId": "review-1",
                   "instanceId": "active", "physicalMachineId": "metal-a"}
        for receipts in ([], [receipt]):
            with self.subTest(receipt_count=len(receipts)):
                report = self.export(capture("task-server-roles", [role], captureId="snapshot"),
                                     capture("role-profile", receipts, "owner-a"))
                mapping = report["observations"][0]["facts"][0]["physicalMapping"]
                self.assertEqual("conflicting", mapping["status"])
                self.assertIsNone(mapping["physicalMachineId"])
                self.assertEqual(["metal-a", "metal-b"], mapping["reportedPhysicalMachineIds"])
                self.assertEqual(len(receipts), len(mapping["profileReceipts"]))

    def test_receipts_bind_to_one_snapshot_and_reporting_instance(self):
        first_runner = {"runnerId": "review-1", "instanceId": "active",
                        "containers": [{"id": "abc"}],
                        "telemetry": {"structure": {"studioContainers": [{"id": "abc"}]}}}
        other_runner = {**first_runner, "runnerId": "review-2"}
        receipt = {"subjectProfile": "task-server-a", "subjectCaptureId": "before",
                   "runnerId": "review-1", "instanceId": "active", "physicalMachineId": "metal-a"}
        old_receipt = {key: value for key, value in receipt.items() if key != "subjectCaptureId"}
        after = {**receipt, "subjectCaptureId": "after", "physicalMachineId": "metal-b"}
        before_capture = capture("task-server-roles", [first_runner, other_runner], captureId="before")
        after_capture = capture("task-server-roles", [first_runner], captureId="after", release="2.0.0",
                                capturedAt="2026-11-28T12:50:00Z")
        report = self.export(
            after_capture,
            capture("role-profile", [receipt, {**receipt, "containerId": "abc", "containerInventory": "containers"},
                                     after, {**after, "containerId": "abc", "containerInventory": "containers"},
                                     {**old_receipt, "containerId": "abc", "containerInventory": "containers"},
                                     {**receipt, "subjectProfile": "other", "physicalMachineId": "wrong"},
                                     {**receipt, "instanceId": "retired", "containerId": "abc", "containerInventory": "containers",
                                      "physicalMachineId": "wrong"},
                                     {**receipt, "containerId": "abc", "containerInventory": "structureContainers",
                                      "physicalMachineId": "metal-structure"},
                                     {**receipt, "subjectCaptureId": "missing", "physicalMachineId": "wrong"}],
                    "owner-a"),
            capture("role-profile", [{**receipt, "physicalMachineId": "wrong"}],
                    "owner-local", "isolated-worktree"),
            before_capture,
        )
        newer, owner, _, older = report["observations"]
        for role, expected in ((newer["facts"][0], "metal-b"), (older["facts"][0], "metal-a")):
            for subject in (role, role["containers"][0]):
                mapping = subject["physicalMapping"]
                self.assertEqual("mapped", mapping["status"])
                self.assertEqual(expected, mapping["physicalMachineId"])
                self.assertEqual([expected], [item["physicalMachineId"] for item in mapping["profileReceipts"]])
        self.assertEqual("unresolved", older["facts"][1]["containers"][0]["physicalMapping"]["status"])
        self.assertEqual("unresolved", newer["facts"][0]["structureContainers"][0]["physicalMapping"]["status"])
        self.assertEqual("metal-structure",
                         older["facts"][0]["structureContainers"][0]["physicalMapping"]["physicalMachineId"])
        self.assertEqual("before", older["captureId"])
        self.assertEqual("before", owner["facts"][0]["subjectCaptureId"])

    def test_container_receipt_does_not_map_reporter_or_unqualified_inventory(self):
        role = {"runnerId": "review-1", "instanceId": "active", "containers": [{"id": "abc"}, {"id": "def"}]}
        receipt = {"subjectCaptureId": "snapshot", "subjectProfile": "task-server-a",
                   "physicalMachineId": "metal-a"}
        report = self.export(
            capture("task-server-roles", [role], captureId="snapshot"),
            capture("role-profile", [
                {**receipt, "containerId": "abc", "containerInventory": "containers",
                 "runnerId": "review-1", "instanceId": "active"},
                {**receipt, "containerId": "def", "containerInventory": "containers"},
                {**receipt, "containerId": "def", "runnerId": "review-1", "instanceId": "active"},
                {"subjectProfile": "task-server-a", "runnerId": "review-1",
                 "instanceId": "active", "physicalMachineId": "legacy"},
            ], "owner-a"),
        )
        row = report["observations"][0]["facts"][0]
        self.assertEqual("unresolved", row["physicalMapping"]["status"])
        self.assertEqual("metal-a", row["containers"][0]["physicalMapping"]["physicalMachineId"])
        self.assertEqual("unresolved", row["containers"][1]["physicalMapping"]["status"])

    def test_rejects_duplicate_role_capture_ids(self):
        result = self.run_export([
            capture("task-server-roles", [{}], captureId="same"),
            capture("monolith-roles", [{}], "monolith", captureId="same"),
        ])
        self.assertEqual(2, result.returncode, result.stderr)
        self.assertEqual("", result.stdout)

    @unittest.skipUnless(sys.platform == "linux", "address-space limit requires Linux")
    def test_rejects_projection_fanout_within_memory_limit(self):
        import resource

        def limit_memory():
            ceiling = 96 * 1024 * 1024
            resource.setrlimit(resource.RLIMIT_AS, (ceiling, ceiling))

        # Repeated inventory rows amplify an otherwise small receipt index.
        # Each input array fits the row cap and the raw file fits the byte cap.
        inventory = [{"id": "container-a"}] * 128
        roles = [{"runnerId": "review-1", "instanceId": "active", "containers": inventory}] * 128
        receipts = [{"subjectProfile": "task-server-a", "subjectCaptureId": "snapshot", "runnerId": "review-1",
                     "instanceId": "active", "containerInventory": "containers", "containerId": "container-a",
                     "physicalMachineId": f"metal-{i}"} for i in range(128)]
        result = self.run_export(
            [capture("task-server-roles", roles, captureId="snapshot"),
             capture("role-profile", receipts, "owner-a")],
            preexec_fn=limit_memory, timeout=15,
        )
        self.assertEqual(2, result.returncode, result.stderr)
        self.assertEqual("", result.stdout)
        self.assertEqual("Capture exceeds 2 MiB after projection. Select a smaller sample.\n",
                         result.stderr)

    def test_projects_queue_phases_and_secrets(self):
        secret = "private metadata sentinel"
        digest = "a" * 64
        report = self.export(
            capture("task-server-quotas", [{"provider": "codex", "subscriptionKey": digest, "hostId": "r1",
                                           "error": secret, "windows": [{"usedPct": 25, "resetLabel": secret}]}]),
            capture("task-server-placement", [{"projectId": "p", "pinnedRunnerId": "r2", "maxParallelism": 1}]),
            capture("task-server-queue", {"count": 1, "tasks": [{"taskKey": "AGT-1", "ageMinutes": 25, "title": secret}]}),
            capture("studio-gates", {"capacity": {"slots": 2}, "use": {"busy": 1, "total": 2}}),
            capture("studio-integration", {"rows": [{"project": "p", "recentIntegrations": [
                {"stagesMs": {"build": 53, "restore": None, secret: 91}, "secondCycleReasons": [secret]}]}]}),
            capture("task-server-roles", [{"runnerId": "r1", "capabilities": [
                {"key": "provider-auth:codex", "detail": secret, "identity": secret}],
                "release": {"imageRef": secret}, "telemetry": {"reviewPlane": {"cpuMax": "max 100000"}}}]),
        )
        self.assertNotIn(secret, json.dumps(report))
        quotas, pins, queue, gates, phases, roles = [row["facts"] for row in report["observations"]]
        self.assertEqual(digest, quotas[0]["subscriptionKey"])
        self.assertEqual("r1", quotas[0]["reportingRunnerId"])
        self.assertTrue(quotas[0]["probeFailed"])
        self.assertEqual("r2", pins[0]["pinnedRunnerId"])
        self.assertEqual(25, queue["tasks"][0]["ageMinutes"])
        self.assertIn("task creation", queue["ageBasis"])
        self.assertEqual(1, gates["use"]["busy"])
        self.assertEqual("max 100000", roles[0]["reviewCgroup"]["cpuMax"])
        stages = phases["projects"][0]["recentIntegrations"][0]["stagesMs"]
        self.assertEqual(53, stages["build"])
        self.assertIsNone(stages["restore"])

    def test_rejects_oversized_malformed_and_undated_inputs(self):
        for data in ([capture("task-server-roles", [{}] * 129)], [capture("studio-gates", [])],
                     [capture("task-server-roles", "x" * (2 * 1024 * 1024))],
                     [capture("task-server-roles", [{"containers": []}, {"containers": [None]}])],
                     [dict(capture("task-server-roles", []), capturedAt="undated")]):
            with self.subTest(size=len(str(data))):
                result = self.run_export(data)
                self.assertEqual(2, result.returncode)
                self.assertEqual("", result.stdout)

    def test_monolith_route_shapes_and_ready_entry_age(self):
        report = self.export(
            capture("monolith-quotas", {"subscriptions": [
                {"cliType": "claude", "window": "Current session", "usedPercent": 7}]}),
            capture("monolith-placement", {"project-a": {"executionLocation": "runner:review-1",
                                                          "maxParallelism": 1}}),
            capture("monolith-queue", {"observedAt": AT, "waitingTaskCount": 2, "items": [
                {"taskKey": "AGT-1", "enteredLaneAt": "2026-11-28T11:20:00Z"},
                {"taskKey": "AGT-2", "enteredLaneAt": "2026-11-28T11:52:00Z"}]}),
        )
        quotas, pins, queue = [row["facts"] for row in report["observations"]]
        self.assertEqual("Current session", quotas[0]["window"])
        self.assertEqual("project-a", pins[0]["projectId"])
        self.assertEqual("runner:review-1", pins[0]["executionLocation"])
        self.assertEqual(30, queue["tasks"][0]["ageMinutes"])
        self.assertIsNone(queue["tasks"][1]["ageMinutes"])


if __name__ == "__main__":
    unittest.main()
