#!/usr/bin/env python3
"""Replay the DEV controller against real disposable Git repositories."""

import copy
import datetime as dt
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

PACKAGE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(PACKAGE / "scripts"))
import dev_delivery as delivery
import dev_delivery_sources as sources
import dev_observations as observations
import deploy_tools as tools
import rehearsal_receipts as proof
from deploy_tools import release_images as images


def git(repo, *args):
    return subprocess.run(["git", "-C", str(repo), "-c", "user.name=Fixture",
                           "-c", "user.email=fixture@example.invalid", *args],
                          capture_output=True, text=True, check=True).stdout.strip()


def record(sha, digest_char):
    return {"schemaVersion": 1, "release": f"v1.2.3-dev.sha{sha}", "commit": sha,
            "images": {key: {"repository": repo, "digest": "sha256:" + digest_char * 64}
                       for key, (repo, _) in images.IMAGES.items()}}


class ControllerTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name)
        self.source = self.root / "source"
        self.source.mkdir()
        git(self.source, "init", "-b", "develop")
        schema = self.source / "backend/Features/Review/AttemptAuthorityService.cs"
        schema.parent.mkdir(parents=True)
        schema.write_text("private const int CurrentSchemaVersion = 7;\n")
        (self.source / "VERSION").write_text("1.2.3\n")
        git(self.source, "add", ".")
        git(self.source, "commit", "-m", "prior")
        self.prior_sha = git(self.source, "rev-parse", "HEAD")
        self.source_remote = self.root / "source.git"
        git(self.root, "clone", "--bare", str(self.source), str(self.source_remote))
        git(self.source, "remote", "add", "origin", str(self.source_remote))
        self.prior = record(self.prior_sha, "a")
        self.env = self.root / "env"
        shutil.copytree(PACKAGE / "flux/environment-repository", self.env)
        git(self.env, "init", "-b", "main")
        (self.env / delivery.RELEASE_ENV).write_text(images.environment_record(self.prior, "dev"))
        git(self.env, "add", ".")
        git(self.env, "commit", "-m", "Initial environment")
        self.remote = self.root / "environment.git"
        git(self.root, "clone", "--bare", str(self.env), str(self.remote))
        self.base = git(self.remote, "rev-parse", "HEAD")
        self.key = self.root / "deploy-key"
        self.key.write_text("fixture-" + os.urandom(16).hex())
        self.key.chmod(0o600)
        credential = patch.dict(os.environ, {"STUDIO_ENV_REPO_KEY_FILE": str(self.key)})
        credential.start()
        self.addCleanup(credential.stop)
        self.config = {"sourceRepository": str(self.source), "sourceUrl": str(self.source_remote),
                       "environmentRepository": str(self.remote), "environmentBranch": "main",
                       "integrationProject": "Studio", "integrationOrigin": "https://studio.example.invalid",
                       "convergenceTimeoutSeconds": 60, "kubeContext": "kori", "fluxRoot": "flux-system",
                       "fluxProductUrl": "https://github.com/agent-orc/agent-studio.git",
                       "bootstrapCommit": self.prior_sha, "platform": "linux/amd64", "environment": "dev"}
        self.controller = delivery.Delivery(self.config, self.root / "journal")
        self.runs = []
        self.line = "green"
        self.last_green = self.prior_sha
        api = patch.object(sources, "source_api", side_effect=self.api)
        api.start()
        self.addCleanup(api.stop)
        self.flux_ready = True
        flux = patch.object(delivery, "flux_observation", side_effect=self.flux)
        flux.start()
        self.addCleanup(flux.stop)
        # Rehearsal API observations are the same shape as the actual DEV API reads.
        self.api_patch = patch.object(observations, "DevApi")
        self.api_mock = self.api_patch.start()
        self.addCleanup(self.api_patch.stop)
        self.config["devTokenFile"] = str(self.root / "dev-token")
        self.api_mock.return_value.get.side_effect = lambda _: {
            "catalogReadable": True, "readers": [{"revision": self.live_record()["commit"], "resolved": True}]}
        p = patch.object(observations, "check_health", side_effect=self.health)
        p.start()
        self.addCleanup(p.stop)
        p = patch.object(observations, "fleet", side_effect=lambda _: self.pods())
        p.start()
        self.addCleanup(p.stop)

    def api(self, _, path):
        if path == "/api/develop-states":
            return [{"project": "Studio", "developState": self.line, "lastGreenSha": self.last_green}]
        return self.runs

    def advance(self, status="green", receipt_sha=None):
        (self.source / "wave").write_text(str(len(self.runs)))
        git(self.source, "add", ".")
        git(self.source, "commit", "-m", "wave")
        git(self.source, "push", "origin", "develop")
        sha = git(self.source, "rev-parse", "HEAD")
        self.runs.insert(0, {"id": f"wave-{len(self.runs)}", "status": status, "kind": "window",
                             "tipSha": receipt_sha or sha, "startedAtUtc": proof.now()})
        self.line = status
        if status == "green":
            self.last_green = receipt_sha or sha
        return sha

    def green(self):
        sha = self.advance()
        self.controller.collect()
        self.stage(sha)
        return sha

    def stage(self, sha):
        directory = self.controller.waves / sha
        wave = proof.read(directory / "wave.json")
        image_record = record(sha, "b")
        recipe = {"sourceSha256": "c" * 64}
        candidate = {"schemaVersion": 1, "wave": wave, "sourceSha256": "c" * 64,
                     "recipe": recipe, "recipeSha256": proof.digest(recipe),
                     "artifactSha256": proof.digest(image_record), "buildStartedAt": proof.now(),
                     "availableAt": proof.now(), "release": image_record}
        proof.write(directory / "candidate.json", candidate)
        proof.write(directory / "release-images.json", image_record)

    def count(self):
        return int(git(self.remote, "rev-list", "--count", "HEAD"))

    def live_record(self):
        text = subprocess.run(["git", "-C", str(self.remote), "show", "HEAD:" + delivery.RELEASE_ENV],
                              capture_output=True, text=True, check=True).stdout
        return delivery.parse_release(text)

    def health(self, _, sample_id):
        row = self.live_record()
        return {"id": sample_id, "status": 200, "commit": row["commit"], "releaseId": row["release"], "at": proof.now()}

    def pods(self):
        row = self.live_record()
        return [{"workload": workload, "imageKey": key, "image": f"{row['images'][key]['repository']}@{row['images'][key]['digest']}",
                 "imageId": f"{row['images'][key]['repository']}@{row['images'][key]['digest']}", "ready": True, "terminating": False}
                for workload, key in observations.WORKLOAD_IMAGES.items()]

    def flux(self, _, release, commit):
        if not self.flux_ready:
            raise tools.ScriptError("Flux not ready")
        self.assertEqual(self.live_record(), release)
        self.assertEqual(git(self.remote, "rev-parse", "HEAD"), commit)
        return {"environmentCommit": commit, "studioRevision": "sha1:" + release["commit"]}

    def tick(self):
        # Reconstruct state each tick to exercise disk replay.
        self.controller.tick(self.controller.state())

    def test_cli_status_hold_and_installation_binding(self):
        config = self.root / "config.json"
        cli_config = self.config | {"environmentRepository": "git@github.com:fixture/dev-env.git"}
        proof.write(config, cli_config)
        def command(action):
            return subprocess.run([sys.executable, str(PACKAGE / "scripts/dev-delivery"), "--config", str(config),
                                   "--journal", str(self.controller.directory), action],
                                  capture_output=True, text=True)
        self.assertEqual(0, command("hold").returncode)
        status = command("status")
        self.assertEqual(0, status.returncode, status.stderr)
        self.assertTrue(json.loads(status.stdout)["held"])
        self.assertEqual(0, command("resume").returncode)
        proof.write(config, cli_config | {"environmentBranch": "wrong"})
        self.assertNotEqual(0, command("status").returncode)

    def test_exact_green_red_stale_and_duplicate_replay(self):
        self.advance("red")
        self.controller.collect()
        self.tick()
        self.assertEqual(1, self.count())
        self.advance(receipt_sha=self.prior_sha)
        self.controller.collect()
        self.tick()
        self.assertEqual([], list(self.controller.waves.glob("*/wave.json")))
        sha = self.green()
        self.tick()
        self.assertEqual(2, self.count())
        self.controller.collect()
        self.tick()
        state = self.controller.state()
        self.assertEqual(2, self.count())
        self.assertEqual(1, len(list(self.controller.waves.glob("*/wave.json"))))
        self.assertEqual(sha, state["live"]["release"]["commit"])
        live = state["live"]
        self.assertEqual("pass", live["smoke"]["result"])
        switch = next(row for row in live["receipts"] if row["kind"] == "switch")
        convergence = next(row for row in live["receipts"] if row["kind"] == "convergence")
        self.assertEqual(switch["environmentCommit"], convergence["environmentCommit"])
        self.assertEqual(sha, convergence["studioRevision"].split(":")[-1])
        canary = next(row for row in reversed(live["receipts"]) if row["kind"] == "canary")
        self.assertEqual(proof.identity(live["release"])["digests"], canary["digests"])
        self.assertEqual("pass", canary["smoke"]["result"])
        self.assertEqual("hold", canary["result"])
        self.assertEqual(["clusters/dev/studio/release.env"], git(self.remote, "diff-tree", "--no-commit-id", "--name-only", "-r", "HEAD").splitlines())
        self.assertTrue(all(field in convergence for field in proof.TIMINGS))

    def test_collect_recovers_green_waves_between_polls_and_stale_replay_cannot_switch(self):
        self.controller.collect()
        older = self.advance()
        newer = self.advance()
        self.controller.collect()
        self.stage(older)
        self.stage(newer)
        self.tick()
        self.assertEqual(newer, self.live_record()["commit"])
        self.assertEqual(2, self.count())
        self.advance(receipt_sha=older)
        self.controller.collect()
        self.tick()
        self.assertEqual(2, self.count())
        self.assertEqual(older, self.controller.state()["supersessions"][0]["commit"])

    def test_pin_collects_builds_and_recovers_descendant_backlog(self):
        first = self.green()
        self.tick()
        self.controller.pin(self.controller.state())
        second = self.green()
        third = self.green()
        self.tick()
        self.assertEqual(2, self.count())
        self.assertEqual(first, self.live_record()["commit"])
        self.assertIsNotNone(self.controller.candidate(second))
        state = self.controller.state()
        state["pin"]["until"] = (proof.instant(proof.now()) - dt.timedelta(seconds=1)).isoformat()
        self.controller.save(state)
        self.tick()
        self.assertEqual(3, self.count())
        self.assertEqual(third, self.live_record()["commit"])
        self.assertEqual([(second, third)], [(row["commit"], row["supersededBy"])
                                            for row in self.controller.state()["supersessions"]])

    def test_rejected_push_retry_lost_reply_and_revert(self):
        sha = self.green()
        hook = self.remote / "hooks/pre-receive"
        hook.write_text("#!/bin/sh\nexit 1\n")
        hook.chmod(0o700)
        self.tick()
        state = self.controller.state()
        self.assertEqual(1, self.count())
        self.assertEqual("publishing", state["deployments"][state["pending"]]["phase"])
        hook.unlink()
        # Simulate the controller stopping after the real push but before journal confirmation.
        with patch.object(self.controller, "verify_publication", side_effect=tools.ScriptError("lost reply")):
            self.tick()
        self.assertEqual(2, self.count())
        self.tick()
        self.assertEqual(2, self.count())
        switched = self.controller.state()["live"]["commit"]
        self.assertEqual(sha, self.live_record()["commit"])
        state = self.controller.state()
        self.controller.rollback(state)
        self.tick()
        self.assertEqual(3, self.count())
        self.assertEqual(self.prior, self.live_record())
        state = self.controller.state()
        self.assertEqual("rollback", state["live"]["operation"])
        self.assertEqual(switched, state["live"]["reverts"])
        self.assertIn(f"This reverts commit {switched}.", git(self.remote, "show", "-s", "--format=%B", "HEAD"))
        self.assertEqual("pass", next(row for row in state["live"]["receipts"] if row["kind"] == "convergence")["result"])
        self.tick()
        self.assertEqual(3, self.count())

    def test_refused_switch_rebases_only_over_unchanged_dev_release(self):
        sha = self.green()
        hook = self.remote / "hooks/pre-receive"
        hook.write_text("#!/bin/sh\nexit 1\n")
        hook.chmod(0o700)
        self.tick()
        hook.unlink()
        (self.env / "operator-note").write_text("unrelated change")
        git(self.env, "add", ".")
        git(self.env, "commit", "-m", "Unrelated environment commit")
        git(self.env, "push", str(self.remote), "main")
        self.tick()
        self.assertEqual(3, self.count())
        self.assertEqual(sha, self.live_record()["commit"])
        self.assertEqual([self.base], self.controller.state()["live"]["previousBases"])
        self.assertEqual("unrelated change", git(self.remote, "show", "HEAD:operator-note"))

    def test_convergence_deadline_holds_switches_and_retry_has_no_extra_commit(self):
        self.green()
        self.flux_ready = False
        self.tick()
        newer = self.green()
        state = self.controller.state()
        current = state["deployments"][state["pending"]]
        current["deadline"] = (proof.instant(proof.now()) - dt.timedelta(seconds=1)).isoformat()
        self.controller.save(state)
        self.tick()
        self.assertEqual(2, self.count())
        state = self.controller.state()
        pending = state["deployments"][state["pending"]]
        self.assertEqual("convergence-held", pending["phase"])
        self.flux_ready = True
        self.controller.retry(state)
        self.assertEqual(2, self.count())
        self.tick()
        self.assertEqual(newer, self.live_record()["commit"])
        self.assertEqual(3, self.count())

    def test_qualified_canary_and_workload_are_bound_to_live_release(self):
        self.green()
        self.tick()
        state = self.controller.state()
        current = state["live"]
        identity = proof.identity(current["release"])
        journal = {"schemaVersion": 1, "runId": "fixture-qualification", "startedAt": current["startedAt"],
                   "candidate": identity, "prior": proof.identity(current["previousRelease"]), "isolationPassed": True,
                   "qualificationPassed": True,
                   "receipts": [proof.receipt(identity, kind, "none", current["startedAt"], "pass", "fixture evidence",
                                               observationSha256="a" * 64, canaries=[{"route": "fixture"}],
                                               workloadReceipt="workload-W4")
                                for kind in delivery.QUALIFICATION_KINDS]}
        path = self.root / "qualification.json"
        wrong = copy.deepcopy(journal)
        wrong["receipts"][0]["digests"]["api"] = "sha256:" + "f" * 64
        proof.write(path, wrong)
        with self.assertRaises(tools.ScriptError):
            self.controller.attach_qualification(state, path)
        proof.write(path, journal)
        self.controller.attach_qualification(self.controller.state(), path)
        self.controller.attach_qualification(self.controller.state(), path)
        live = self.controller.state()["live"]
        self.assertEqual(1, len(live["qualificationJournals"]))
        self.assertEqual("pass", next(row for row in reversed(live["receipts"]) if row["kind"] == "canary")["result"])


class BuildTests(unittest.TestCase):
    def test_registry_retry_reuses_pushed_images_and_freezes_manifest(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            source = root / "source"
            source.mkdir()
            git(source, "init", "-b", "develop")
            (source / "VERSION").write_text("1.2.3\n")
            for dockerfile in sources.DOCKERFILES.values():
                path = source / dockerfile
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text("FROM scratch\n")
            definition = source / ".agent-studio/project.yml"
            definition.parent.mkdir()
            definition.write_text("""release:
  identity:
    - package: CodingAgentRunner
      ecosystem: nuget
      source: backend/packages.lock.json
    - package: coding-agent-chat
      ecosystem: npm
      source: frontend/package-lock.json
  restore:
    - dotnet restore
    - npm ci
""")
            proof.write(source / "backend/packages.lock.json", {"dependencies": {
                "net10.0": {"CodingAgentRunner": {"resolved": "1.0.0", "contentHash": "carhash"}}}})
            proof.write(source / "frontend/package-lock.json", {"packages": {"node_modules/coding-agent-chat": {
                "version": "2.0.0", "resolved": "https://registry.example.invalid/chat.tgz", "integrity": "sha512-cachash"}}})
            proof.write(source / "frontend/package.json", {"dependencies": {"coding-agent-chat": "2.0.0"}})
            git(source, "add", ".")
            git(source, "commit", "-m", "Exact source")
            sha = git(source, "rev-parse", "HEAD")
            provenance = root / "artifacts.json"
            proof.write(provenance, {
                "car": {"1.0.0": {"version": "1.0.0", "commit": "a" * 40, "tag": "v1.0.0", "integrity": "sha512-carhash"}},
                "cac": {"2.0.0": {"version": "2.0.0", "commit": "b" * 40, "tag": "v2.0.0", "integrity": "sha512-cachash"}},
            })
            token = root / "registry-token"
            token.write_text("fixture-" + os.urandom(16).hex())
            token.chmod(0o600)
            config = {"sourceRepository": str(source), "platform": "linux/amd64", "artifactIdentitiesFile": str(provenance)}
            controller = delivery.Delivery(config, root / "journal")
            directory = controller.waves / sha
            wave = {"commit": sha, "observedAt": proof.now(), "runId": "wave"}
            proof.write(directory / "wave.json", wave)
            tags, labels, pushes = {}, {}, []
            real_run = tools.run

            def fake_run(argv, **kwargs):
                if argv[0] != "fixture-docker":
                    return real_run(argv, **kwargs)
                if argv[1] == "login":
                    self.assertEqual(token.read_text(), kwargs["input_text"])
                else:
                    self.assertEqual(["buildx", "build", "--push"], argv[1:4])
                    reference = argv[argv.index("--tag") + 1]
                    pushes.append(reference)
                    manifest = proof.read(Path(kwargs["cwd"]) / "build-manifest.json")
                    self.assertEqual(sha, manifest["commit"])
                    digest = "sha256:" + proof.digest(reference)
                    tags[reference] = digest
                    labels[reference.split(":")[0] + "@" + digest] = dict(
                        argv[index + 1].split("=", 1) for index, value in enumerate(argv) if value == "--label")
                    if len(pushes) == 2:
                        raise tools.ScriptError("lost registry reply after publication")
                return subprocess.CompletedProcess(argv, 0, stdout="", stderr="")

            with patch.dict(os.environ, {"DOCKER": "fixture-docker", "STUDIO_REGISTRY_TOKEN_FILE": str(token)}), \
                    patch.object(tools, "run", side_effect=fake_run), \
                    patch.object(tools, "registry_digest", side_effect=lambda ref, _: tags.get(ref)), \
                    patch.object(sources, "registry_labels", side_effect=lambda ref, _: labels[ref]):
                with self.assertRaises(tools.ScriptError):
                    controller.build()
                self.assertFalse((directory / "candidate.json").exists())
                self.assertEqual(2, len(pushes))
                progress = proof.read(directory / "build.json")
                manifest_before = (directory / "build-manifest.json").read_bytes()
                progress["retryAfter"] = (proof.instant(proof.now()) - dt.timedelta(seconds=1)).isoformat()
                proof.write(directory / "build.json", progress)
                controller.build()
                manifest = controller.candidate(sha)
                self.assertEqual(5, len(pushes))
                self.assertEqual(manifest_before, (directory / "build-manifest.json").read_bytes())
                self.assertEqual(manifest["release"], images.load(directory / "release-images.json", released=True))
                self.assertEqual(manifest["recipeSha256"], proof.digest(manifest["recipe"]))
                self.assertEqual(5, len(manifest["release"]["images"]))
                before = (directory / "candidate.json").read_bytes()
                controller.build()
                self.assertEqual(5, len(pushes))
                self.assertEqual(before, (directory / "candidate.json").read_bytes())


class FluxTests(unittest.TestCase):
    def test_both_revisions_digests_and_generation_are_required(self):
        sha, env_sha = "a" * 40, "b" * 40
        release = record(sha, "c")

        def resource(revision, spec):
            return {"metadata": {"generation": 2, "annotations": {"agent-studio/release": release["release"]}},
                    "spec": spec, "status": {"lastAppliedRevision": "main@sha1:" + revision, "observedGeneration": 2,
                                             "conditions": [{"type": "Ready", "status": "True", "observedGeneration": 2}]}}
        objects = {
            "flux-system": resource(env_sha, {"path": "./clusters/dev"}),
            "studio-dev": resource(sha, {"path": "./deploy/k8s/overlays/dev", "wait": True,
                                         "sourceRef": {"kind": "GitRepository", "name": "studio-dev"},
                                         "images": [{"name": row["repository"], "digest": row["digest"]} for row in release["images"].values()]}),
            "source": {"spec": {"ref": {"commit": sha}, "url": "https://example.invalid/studio"}},
        }

        def read(argv, **kwargs):
            key = "source" if argv[6].startswith("gitrepositories") else argv[7]
            return subprocess.CompletedProcess(argv, 0, stdout=json.dumps(objects[key]))

        config = {"fluxRoot": "flux-system", "kubeContext": "kori", "fluxProductUrl": "https://example.invalid/studio"}
        with patch.object(tools, "run", side_effect=read):
            self.assertEqual(env_sha, delivery.flux_observation(config, release, env_sha)["environmentCommit"])
            objects["studio-dev"]["status"]["observedGeneration"] = 1
            with self.assertRaises(tools.ScriptError):
                delivery.flux_observation(config, release, env_sha)
            objects["studio-dev"]["status"]["observedGeneration"] = 2
            objects["flux-system"]["status"]["lastAppliedRevision"] = "main@sha1:" + sha
            with self.assertRaises(tools.ScriptError):
                delivery.flux_observation(config, release, env_sha)
            objects["flux-system"]["status"]["lastAppliedRevision"] = "main@sha1:" + env_sha
            objects["studio-dev"]["spec"]["images"][0]["digest"] = "sha256:" + "f" * 64
            with self.assertRaises(tools.ScriptError):
                delivery.flux_observation(config, release, env_sha)


if __name__ == "__main__":
    unittest.main()
