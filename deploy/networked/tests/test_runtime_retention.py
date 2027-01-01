"""AGT-5032: runtime catalog retention follows live readers and rollback evidence."""

import datetime as dt
import json
from pathlib import Path
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))

from runtime_fleet import CatalogHost, Release, cohort_response, deploy_spec, publication_holds, reader, sha256
import deploy
import remote_host as remote


def review_image(release):
    return f"registry.example/review@sha256:{release.api_digest[::-1]}"


def installed(release):
    """The readers a standard deploy of this release installs: gate, coding and review runner."""
    return [{"role": "gate", "release": f"gate-{release.number}", "archive": "gate_worker"},
            {"role": "runner", "host": "coding", "release": f"coding-{release.number}", "integrity": None,
             "archive": "agent_host"},
            {"role": "runner", "host": "review", "release": f"review-{release.number}",
             "integrity": review_image(release), "archive": "agent_host"}]


def fleet(release, *extra):
    """What Studio observes once this release runs everywhere."""
    return [release.studio(),
            reader("gate", "ssh:gate", f"gate-{release.number}", release.commit, None, "ssh-gate"),
            reader("runner", "coding/1", f"coding-{release.number}", release.commit),
            reader("runner", "review/2", f"review-{release.number}", release.commit, review_image(release)),
            *extra]


class RuntimeRetentionTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.host = CatalogHost(self.root / "studio")
        self.releases = [None] + [self.host.register(Release(self.root, number)) for number in range(1, 5)]
        # A review worker of release 1 still holds an unresolved lease after its instance was replaced.
        first = self.releases[1]
        self.old_worker = reader("runner", "review/old-instance", "review-1", first.commit, review_image(first),
                                 "review-lease")

    def deploy(self, number, cohort, **write):
        release, previous = self.releases[number], self.releases[number - 1]
        return self.host.write(deploy_spec(self.host, release, previous, installed(release), cohort), release, **write)

    def owners(self):
        return [item["owner"] for item in self.host.generations()]

    def archives(self):
        return {path.name for path in self.host.catalog.glob("*.zip")}

    def assert_every_record_resolves(self):
        for record in self.host.records():
            self.assertEqual(record["sha256"], sha256(self.host.catalog / record["archive"]), record)

    def three_generations(self):
        self.deploy(1, fleet(self.releases[1]))
        self.deploy(2, fleet(self.releases[2], self.old_worker))
        return self.deploy(3, fleet(self.releases[3], self.old_worker))

    def test_overlapping_generations_keep_an_older_unresolved_worker_until_checked_retirement(self):
        third = self.three_generations()
        first, second, candidate, fourth_owner = (deploy_spec(self.host, self.releases[number], None, [], None)["owner"]
                                                  for number in range(1, 5))
        # The fixed two-generation rule pruned release 1 here (Deploy 77); its worker still reads it.
        self.assertEqual([], publication_holds(self.host, fleet(self.releases[3], self.old_worker)))
        self.assertEqual([], third["pruned"])
        self.assertEqual([], third["removedArchives"])
        retention = third["retention"]
        self.assertEqual("applied", retention["status"])
        self.assertEqual({first: "live", second: "rollback", candidate: "candidate"},
                         {item["owner"]: item["reason"] for item in retention["retained"]})
        self.assertEqual(self.releases[2].commit, retention["rollback"]["commit"])
        self.assertEqual({"studio", "gate", "runner"}, {item["role"] for item in retention["rollback"]["artifacts"]})
        old = next(item for item in retention["observedReaders"] if item["instance"] == "review/old-instance")
        self.assertTrue(old["resolved"])
        self.assertTrue((self.host.catalog / old["archive"]).is_file())
        # Compatible runtime publication stays green for every live reader.
        self.assertEqual([], publication_holds(self.host, fleet(self.releases[3], self.old_worker)))
        self.assert_every_record_resolves()

        # The old worker finished: the next deploy retires releases 1 and 2 after checking the cohort.
        before = self.host.records()
        fourth = self.deploy(4, fleet(self.releases[4]))

        self.assertEqual("applied", fourth["retention"]["status"])
        self.assertEqual({first, second}, {item["owner"] for item in fourth["retention"]["retired"]})
        retired = [record for record in before if record["revision"] in (self.releases[1].commit,
                                                                          self.releases[2].commit)]
        self.assertEqual(sorted(map(json.dumps, retired)), sorted(map(json.dumps, fourth["pruned"])))
        self.assertEqual(sorted({record["archive"] for record in retired}), fourth["removedArchives"])
        self.assertEqual({record["archive"] for record in self.host.records()}, self.archives())
        self.assertEqual([candidate, fourth_owner], self.owners())
        self.assertEqual({self.releases[3].commit, self.releases[4].commit},
                         {record["revision"] for record in self.host.records()})
        # Every artifact a live reader or the intended rollback references still resolves.
        self.assertEqual([], publication_holds(self.host, fleet(self.releases[4])))
        self.assertEqual([], publication_holds(self.host, fleet(self.releases[3])))
        self.assertEqual(self.releases[3].commit, fourth["retention"]["rollback"]["commit"])
        self.assert_every_record_resolves()

    def test_an_unknown_reader_holds_retirement_and_publication(self):
        self.three_generations()
        lease = reader("runner", "review/gone-instance", None, None, None, "review-lease")
        records = self.host.records()

        result = self.deploy(4, fleet(self.releases[4], lease))

        self.assertEqual("held", result["retention"]["status"])
        self.assertIn("runner reader review/gone-instance reports no release identity", result["retention"]["held"])
        self.assertEqual(([], []), (result["pruned"], result["removedArchives"]))
        self.assertEqual([], result["retention"]["retired"])
        self.assertTrue(all(record in self.host.records() for record in records))
        self.assertEqual(["unknown runner review/gone-instance"],
                         publication_holds(self.host, fleet(self.releases[4], lease)))

    def test_a_missing_reader_holds_retirement_and_publication(self):
        self.three_generations()
        ghost = reader("runner", "coding/ghost", "coding-ghost", self.releases[1].commit)

        result = self.deploy(4, fleet(self.releases[4], ghost))

        self.assertEqual("held", result["retention"]["status"])
        self.assertTrue(any("coding-ghost" in reason and "matches 0 catalog records" in reason
                            for reason in result["retention"]["held"]))
        self.assertEqual([], result["pruned"])
        self.assertEqual({release.commit for release in self.releases[1:]},
                         {record["revision"] for record in self.host.records()})
        self.assertEqual(["no single artifact for runner coding-ghost"],
                         publication_holds(self.host, fleet(self.releases[4], ghost)))

    def test_a_missing_live_archive_holds_without_deleting_records(self):
        self.three_generations()
        old = next(record for record in self.host.records() if record["release"] == "review-1")
        (self.host.catalog / old["archive"]).unlink()

        result = self.deploy(4, fleet(self.releases[4], self.old_worker))

        self.assertEqual("held", result["retention"]["status"])
        self.assertTrue(any(old["archive"] in reason for reason in result["retention"]["held"]))
        self.assertIn(old, self.host.records())
        self.assertEqual([], result["removedArchives"])

    def test_a_catalog_write_retry_preserves_referenced_artifacts(self):
        self.deploy(1, fleet(self.releases[1]))
        self.deploy(2, fleet(self.releases[2]))
        # A copy failure changes nothing that a record references.
        before = (self.host.catalog / "catalog.json").read_bytes()
        with self.assertRaisesRegex(RuntimeError, "docker cp exited 1"):
            self.deploy(3, fleet(self.releases[3]), fail_cp=True)
        self.assertEqual(before, (self.host.catalog / "catalog.json").read_bytes())
        self.assert_every_record_resolves()

        # The attempt dies after the catalog, before the generations and the archive cleanup.
        original = remote.write_catalog_file

        def interrupted(path, value):
            if path.name == "deploy-generations.json":
                raise OSError("disk full")
            original(path, value)

        with patch.object(remote, "write_catalog_file", side_effect=interrupted):
            with self.assertRaisesRegex(OSError, "disk full"):
                self.deploy(3, fleet(self.releases[3]))
        self.assert_every_record_resolves()
        self.assertEqual(2, len(self.host.generations()))

        retried = self.deploy(3, fleet(self.releases[3]))

        self.assertEqual("applied", retried["retention"]["status"])
        self.assert_every_record_resolves()
        self.assertEqual({record["archive"] for record in self.host.records()}, self.archives())
        self.assertEqual({self.releases[2].commit, self.releases[3].commit},
                         {record["revision"] for record in self.host.records()})
        self.assertEqual([], publication_holds(self.host, fleet(self.releases[3])))
        # A repeated write of the same deploy adds no generation and removes nothing referenced.
        again = self.deploy(3, fleet(self.releases[3]))
        self.assertEqual(([], []), (again["pruned"], again["removedArchives"]))
        self.assertEqual(2, len(self.host.generations()))

    def test_generations_from_before_retention_treat_the_newest_as_the_rollback(self):
        self.deploy(1, None)
        self.deploy(2, None)
        legacy = [{"owner": item["owner"], "records": item["records"]} for item in self.host.generations()]
        (self.host.catalog / "deploy-generations.json").write_text(json.dumps(legacy))

        result = self.deploy(3, fleet(self.releases[3]))

        self.assertEqual("applied", result["retention"]["status"])
        self.assertEqual(legacy[1]["owner"], result["retention"]["rollback"]["owner"])
        self.assertEqual([legacy[0]["owner"]], [item["owner"] for item in result["retention"]["retired"]])

    def test_a_write_without_retention_only_adds_records(self):
        for number in range(1, 5):
            self.deploy(number, None)
        self.assertEqual(4, len(self.host.generations()))
        # Studio, gate, coding and review records of each release.
        self.assertEqual(16, len(self.host.records()))
        self.assert_every_record_resolves()

    def test_retention_is_bound_to_the_installation(self):
        self.deploy(1, fleet(self.releases[1]))
        before = (self.host.catalog / "catalog.json").read_bytes()
        self.host.installation = "other-installation"
        with self.assertRaisesRegex(RuntimeError, "belongs to installation fixture-installation"):
            self.deploy(2, fleet(self.releases[2]))
        self.assertEqual(before, (self.host.catalog / "catalog.json").read_bytes())

    def test_a_cohort_of_another_studio_adds_records_but_keeps_admission_closed(self):
        self.three_generations()
        foreign = fleet(self.releases[4])
        foreign[0] = self.releases[3].studio()
        with self.assertRaisesRegex(RuntimeError, "does not come from this installation's candidate Studio"):
            self.deploy(4, foreign)
        # The candidate records are added and nothing is pruned.
        self.assertEqual({release.commit for release in self.releases[1:]},
                         {record["revision"] for record in self.host.records()})

    def test_an_unresolved_candidate_reader_keeps_admission_closed(self):
        self.deploy(1, fleet(self.releases[1]))
        stray = reader("runner", "coding/3", "coding-unknown", self.releases[2].commit)
        with self.assertRaisesRegex(RuntimeError, "candidate runner coding-unknown of coding/3 has no catalog record"):
            self.deploy(2, fleet(self.releases[2], stray))
        self.assertEqual({self.releases[1].commit, self.releases[2].commit},
                         {record["revision"] for record in self.host.records()})

    def test_a_rollback_without_its_generation_holds_retirement(self):
        self.deploy(1, fleet(self.releases[1]))
        self.deploy(2, fleet(self.releases[2]))
        release = self.releases[3]
        spec = deploy_spec(self.host, release, self.releases[4], installed(release), fleet(release))
        result = self.host.write(spec, release)
        self.assertEqual("held", result["retention"]["status"])
        self.assertIn(f"the rollback release {self.releases[4].commit} has no catalog generation",
                      result["retention"]["held"])


class StandardDeployRehearsalTests(unittest.TestCase):
    """Three standard deploys through deploy.run_deploy with the real catalog writer."""

    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.host = CatalogHost(self.root / "studio")
        self.manifest = {"schema": 1, "targetEnvironment": self.host.installation,
                         "hosts": [{"id": "server", "role": "server", "target": "server"},
                                   {"id": "gate", "role": "gate", "target": "gate"},
                                   {"id": "engine", "role": "engine", "target": "engine"},
                                   {"id": "coding", "role": "coding", "target": "coding", "drainClients": ["coding-1"]},
                                   {"id": "review", "role": "review", "target": "review", "drainClients": ["review-1"]}],
                         "commands": {}, "quietPoint": {"deadlineSeconds": 5, "pollSeconds": 0.1}}
        self.manifest_path = self.root / "manifest.json"
        self.manifest_path.write_text(json.dumps(self.manifest))
        self.leases = []
        self.actions = []

    def run_deploy(self, release, previous):
        self.release, self.live = release, {"studio": previous.studio(),
                                            "gate": reader("gate", "ssh:gate", f"gate-{previous.number}",
                                                           previous.commit, None, "ssh-gate"),
                                            "coding": reader("runner", "coding/1", f"coding-{previous.number}",
                                                             previous.commit),
                                            "review": reader("runner", "review/2", f"review-{previous.number}",
                                                             previous.commit, review_image(previous))}
        args = SimpleNamespace(commit=release.commit, manifest=str(self.manifest_path),
                               manifest_sha256=deploy.digest(self.manifest_path.read_bytes()))
        state = deploy.initial_state(args, self.manifest)
        identities = {host["id"]: {"commit": previous.commit} for host in self.manifest["hosts"]}
        identities["server"] = previous.snapshot()
        state.update(operatorRequest={"liveIdentities": identities, "healthDeadlineSeconds": 5},
                     planExpiresAtUtc=(deploy.utc() + dt.timedelta(minutes=5)).isoformat(),
                     artifacts=release.artifacts(), rollbackApproved=False)
        journal = self.root / f"journal-{release.number}.json"
        self.actions.clear()
        with patch.object(deploy, "execute", side_effect=self.dispatch), \
                patch.object(deploy, "snapshot", side_effect=lambda _, current: current.update(previous={
                    key: {"role": key, "target": key, "value": value} for key, value in identities.items()})):
            try:
                deploy.run_deploy(args, self.manifest, state, journal, build_complete=True)
            finally:
                deploy.finish_record(state, journal)
        return json.loads(journal.read_text())

    def dispatch(self, manifest, action, state, host=None, timeout=None, **extra):
        self.actions.append(action)
        release, number = self.release, self.release.number
        answers = {
            "host_drain": {"ok": True, "clientId": extra.get("client_id"), "draining": True},
            "host_status": {"ok": True, "clientId": extra.get("client_id"), "draining": True, "running": []},
            "host_resume": {"ok": True, "admitting": True},
            "preflight": {"checkedAtUtc": deploy.timestamp(), "allowed": True, "blockers": [],
                          "facts": {"pendingPushes": [], "activeCommits": [], "flights": []}},
            "work_state": {"formedBatches": [], "runningGates": [], "pendingPushes": [],
                           "checkedAtUtc": deploy.timestamp()},
            "review_idle": {"idle": True}, "drain": {"drained": True}, "resume": {"admitting": True},
            "integration_switch_window": {"supported": True, "gateBusy": False},
            "gate_publish": {"commit": release.commit, "artifactRef": str(release.gate_worker),
                             "release": f"gate-{number}", "workerPath": f"/gate/{number}/OrchestratorApi.dll"},
            "gate_verify": {"sha256": sha256(release.gate_worker)},
            "server_switch": {"switched": True},
            "server_health": {"owned": True, "healthy": True, "matched": True, "commit": release.commit},
            "engine_switch": {"switched": True}, "engine_health": {"healthy": True, "commit": release.commit},
            "coding_install": {"installed": True, "releaseId": f"coding-{number}"},
            "coding_health": {"healthy": True, "commit": release.commit}, "model_probe": {"accepted": True},
            "review_copy": {"sha256": sha256(release.agent_host)},
            "review_build": {"commit": release.commit, "agentHostSha256": sha256(release.agent_host),
                             "planDigest": "plan", "imageRef": review_image(release), "releaseId": f"review-{number}"},
            "review_recreate": {"recreated": True},
            "review_verify": {"planDigest": "plan", "imageRef": review_image(release), "commit": release.commit},
        }
        if action == "server_switch":
            self.live.update(studio=release.studio(),
                             gate=reader("gate", "ssh:gate", f"gate-{number}", release.commit, None, "ssh-gate"))
        elif action == "coding_install":
            self.live["coding"] = reader("runner", "coding/1", f"coding-{number}", release.commit)
        elif action == "review_recreate":
            self.live["review"] = reader("runner", "review/2", f"review-{number}", release.commit,
                                         review_image(release))
        elif action == "runtime_readers":
            return cohort_response(self.host, [*self.live.values(), *self.leases])
        elif action == "runtime_catalog":
            try:
                return self.host.write(json.loads(extra["runtime_catalog"]), release)
            except RuntimeError as error:
                raise deploy.DeployError(f"command exited 1: {error}") from error
        if action not in answers:
            self.fail(f"unexpected command: {action}")
        return answers[action]

    def test_standard_rehearsal_journal_names_observed_readers_and_the_rollback_artifact(self):
        releases = [self.host.register(Release(self.root, number)) for number in range(1, 5)]
        # Release 1 is already installed with its catalog generation.
        self.host.write(deploy_spec(self.host, releases[0], None, installed(releases[0]), None), releases[0])
        self.leases.append(reader("runner", "review/old-instance", "review-1", releases[0].commit,
                                  review_image(releases[0]), "review-lease"))
        self.run_deploy(releases[1], releases[0])
        record = self.run_deploy(releases[2], releases[1])

        self.assertEqual("passed", record["status"])
        names = [step["step"] for step in record["steps"]]
        self.assertLess(names.index("host_resume:review:review-1"), names.index("runtime_catalog"))
        self.assertLess(names.index("runtime_catalog"), names.index("resume"))
        catalog = record["runtimeCatalog"]
        self.assertEqual("applied", catalog["status"])
        self.assertEqual([], catalog["unresolvedReaders"])
        observed = {item["instance"]: item for item in catalog["observedReaders"]}
        self.assertEqual({"studio", "ssh:gate", "coding/1", "review/2", "review/old-instance"}, set(observed))
        self.assertEqual("review-1", observed["review/old-instance"]["release"])
        self.assertTrue(all(item["resolved"] for item in observed.values()))
        rollback = catalog["retention"]["rollback"]
        self.assertEqual(releases[1].commit, rollback["commit"])
        self.assertEqual({"studio", "gate", "runner"}, {item["role"] for item in rollback["artifacts"]})
        for item in rollback["artifacts"]:
            self.assertTrue((self.host.catalog / item["archive"]).is_file())
        self.assertEqual({"candidate", "rollback", "live"},
                         {item["reason"] for item in catalog["retention"]["retained"]})
        self.assertEqual([], catalog["pruned"])

        # The old review worker finished. The next deploy retires releases 1 and 2.
        self.leases.clear()
        record = self.run_deploy(releases[3], releases[2])
        retention = record["runtimeCatalog"]["retention"]
        self.assertEqual(2, len(retention["retired"]))
        self.assertEqual({releases[2].commit, releases[3].commit},
                         {item["revision"] for item in self.host.records()})
        self.assertEqual([], publication_holds(self.host, [*self.live.values()]))

    def test_an_unavailable_cohort_adds_records_prunes_nothing_and_keeps_admission_closed(self):
        releases = [self.host.register(Release(self.root, number)) for number in range(1, 4)]
        self.host.write(deploy_spec(self.host, releases[0], None, installed(releases[0]), None), releases[0])
        self.run_deploy(releases[1], releases[0])
        before = self.host.records()
        original = self.dispatch

        def unavailable(manifest, action, state, host=None, timeout=None, **extra):
            if action == "runtime_readers":
                self.actions.append(action)
                raise deploy.DeployError("command exited 1: studio-op")
            return original(manifest, action, state, host, timeout, **extra)

        self.dispatch = unavailable
        with patch.object(deploy.time, "sleep"):
            with self.assertRaisesRegex(deploy.DeployError, "runtime reader cohort unavailable"):
                self.run_deploy(releases[2], releases[1])
        record = json.loads((self.root / "journal-3.json").read_text())
        self.assertEqual("held", record["runtimeCatalog"]["status"])
        self.assertNotIn("resume", self.actions)
        self.assertEqual(3, self.actions.count("runtime_readers"))
        self.assertTrue(all(item in self.host.records() for item in before))
        self.assertIn(releases[2].commit, {item["revision"] for item in self.host.records()})


if __name__ == "__main__":
    unittest.main()
