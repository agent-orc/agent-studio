"""Fake-host checks for the repository-owned networked adapter."""

import importlib.util
import io
import json
import os
from pathlib import Path
import subprocess
import tarfile
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]


def module(name):
    spec = importlib.util.spec_from_file_location(name, ROOT / f"{name}.py")
    loaded = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(loaded)
    return loaded


adapter = module("host_adapter")
remote = module("remote_host")
deploy = module("deploy")


class HostAdapterTests(unittest.TestCase):
    def test_serving_candidate_runs_with_read_only_mounts_and_reports_next_generation(self):
        revision = "a" * 40
        responses = [
            json.dumps({"formatVersion": 1, "currentGeneration": 4, "nextGeneration": 5,
                        "releaseSha": revision}),
            revision,
        ]
        with patch.object(remote, "run", side_effect=responses) as docker:
            self.assertEqual(5, remote.verify_serving_candidate("pinned-image", Path("/w"), Path("/h")))
        argv = docker.call_args_list[0].args[0]
        self.assertIn("--read-only", argv)
        self.assertEqual("none", argv[argv.index("--network") + 1])
        self.assertIn("type=bind,src=/w,dst=/data/workspace,readonly", argv)
        self.assertIn("type=bind,src=/h,dst=/data/home,readonly", argv)

    def test_managed_switch_keeps_owner_running_when_candidate_is_incompatible(self):
        with tempfile.TemporaryDirectory() as folder:
            env = Path(folder) / ".env"
            # A durable marker still forces verification after the env key is lost.
            (Path(folder) / "workspace" / ".serving-authority").mkdir(parents=True)
            env.write_text(f"STUDIO_DATA_DIR={folder}\n")
            host = {"envFile": str(env), "composeDir": folder}
            with patch.object(remote, "verify_serving_candidate", side_effect=RuntimeError("incompatible")), \
                    patch.object(remote, "run") as docker:
                with self.assertRaisesRegex(RuntimeError, "incompatible"):
                    remote.switch_server(host, "old-image", {"STUDIO_API_DIGEST": "replacement"})
                docker.assert_not_called()
            self.assertEqual(f"STUDIO_DATA_DIR={folder}\n", env.read_text())

    def test_managed_rollback_stops_the_owner_and_installs_the_verified_generation(self):
        with tempfile.TemporaryDirectory() as folder:
            env = Path(folder) / ".env"
            original = f"STUDIO_DATA_DIR={folder}\nSTUDIO_SERVING_GENERATION=4\n"
            env.write_text(original)
            host = {"envFile": str(env), "composeDir": folder}

            def compose_command(argv, cwd):
                if argv[4] == "config":
                    self.assertEqual(original, env.read_text())
                    candidate = remote.env_read(argv[3])
                    self.assertEqual("previous-digest", candidate["STUDIO_API_DIGEST"])
                    return json.dumps({"services": {"api": {"environment": {
                        "ServingGeneration__Requested": candidate["STUDIO_SERVING_GENERATION"],
                    }}}})
                self.assertEqual(str(env), argv[3])
                self.assertEqual("5", remote.env_read(env)["STUDIO_SERVING_GENERATION"])
                return ""

            with patch.object(remote, "verify_serving_candidate", return_value=5) as verify, \
                    patch.object(remote, "run", side_effect=compose_command) as docker:
                remote.switch_server(host, "previous-release", {"STUDIO_API_DIGEST": "previous-digest"})
            verify.assert_called_once_with("previous-release", Path(folder) / "workspace", Path(folder) / "home")
            self.assertEqual(["stop", "api"], docker.call_args_list[1].args[0][-2:])
            self.assertEqual(["--wait", "--wait-timeout", "180", "api", "frontend"],
                             docker.call_args_list[2].args[0][-5:])

    def test_wrong_rendered_generation_leaves_owner_and_environment_untouched(self):
        with tempfile.TemporaryDirectory() as folder:
            env = Path(folder) / ".env"
            original = f"STUDIO_DATA_DIR={folder}\nSTUDIO_SERVING_GENERATION=4\n"
            env.write_text(original)
            host = {"envFile": str(env), "composeDir": folder}
            rendered = {"services": {"api": {"environment": {"ServingGeneration__Requested": "4"}}}}
            with patch.object(remote, "verify_serving_candidate", return_value=5), \
                    patch.object(remote, "run", return_value=json.dumps(rendered)) as docker:
                with self.assertRaisesRegex(RuntimeError, "verified serving generation"):
                    remote.switch_server(host, "incoming", {"STUDIO_API_DIGEST": "incoming-digest"})
                docker.assert_called_once()
                self.assertEqual("config", docker.call_args.args[0][4])
            self.assertEqual(original, env.read_text())
            self.assertEqual([], list(Path(folder).glob(".networked-env-*")))

    def test_overlapping_switch_is_refused_through_successor_activation(self):
        with tempfile.TemporaryDirectory() as folder:
            env = Path(folder) / ".env"
            env.write_text(f"STUDIO_DATA_DIR={folder}\nSTUDIO_SERVING_GENERATION=4\n")
            host = {"envFile": str(env), "composeDir": folder}
            rendered = {"services": {"api": {"environment": {"ServingGeneration__Requested": "5"}}}}

            def try_overlapping_switch():
                with self.assertRaisesRegex(RuntimeError, "another server switch is in progress"):
                    remote.switch_server(host, "contender", {"STUDIO_API_DIGEST": "contender-digest"})

            def verify_candidate(image, workspace, home):
                if image == "successor":
                    try_overlapping_switch()
                return 5

            def compose_command(argv, cwd):
                if argv[4] == "config":
                    return json.dumps(rendered)
                if argv[4] == "up" and remote.env_read(env)["STUDIO_API_DIGEST"] == "successor-digest":
                    try_overlapping_switch()
                return ""

            with patch.object(remote, "verify_serving_candidate", side_effect=verify_candidate) as verify, \
                    patch.object(remote, "run", side_effect=compose_command) as docker:
                remote.switch_server(host, "successor", {"STUDIO_API_DIGEST": "successor-digest"})
            verify.assert_called_once()
            self.assertEqual(["config", "stop", "up"], [call.args[0][4] for call in docker.call_args_list])
            self.assertEqual("successor-digest", remote.env_read(env)["STUDIO_API_DIGEST"])

    def test_example_requires_running_compose_project_labels(self):
        example = json.loads((ROOT / "manifest.example.json").read_text())
        hosts = {host["role"]: host for host in example["hosts"]}
        self.assertEqual(hosts["server"]["composeProject"], "SET_RUNNING_SERVER_COMPOSE_PROJECT")
        self.assertEqual(hosts["engine"]["engineComposeProject"], "SET_RUNNING_ENGINE_COMPOSE_PROJECT")

    def test_review_image_prune_keeps_current_previous_and_other_containers(self):
        calls = []

        def docker(argv):
            calls.append(argv)
            if argv[:3] == ["docker", "ps", "-aq"]:
                return "gate"
            if argv[:3] == ["docker", "inspect", "--format"]:
                return "in-use"
            if argv[:3] == ["docker", "image", "ls"]:
                return "current\nprevious\nold\nin-use"
            if argv[:3] == ["docker", "image", "inspect"]:
                if argv[4] == "{{.Id}}":
                    return argv[-1]
                return json.dumps({"tags": ["example/review:old", "unrelated:keep"], "digests": []})
            return ""

        with patch.object(remote, "run", docker):
            self.assertEqual(["example/review:old"],
                             remote.prune_review_images("example/review", "current", "previous"))
        self.assertEqual([["docker", "image", "rm", "example/review:old"]],
                         [call for call in calls if call[:3] == ["docker", "image", "rm"]])

    @staticmethod
    def release_archive(path):
        with tarfile.open(path, "w:gz") as stream:
            payload = b"release contents"
            info = tarfile.TarInfo("agent-host")
            info.size = len(payload)
            stream.addfile(info, io.BytesIO(payload))
        return adapter.sha(path)

    def test_interrupted_release_extraction_can_retry(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            archive = root / "release.tar.gz"
            checksum = self.release_archive(archive)
            releases = root / "releases"
            original = tarfile.TarFile.extractall

            def interrupted(stream, destination, **kwargs):
                (Path(destination) / "partial").write_text("unfinished")
                raise OSError("interrupted extraction")

            with patch.object(tarfile.TarFile, "extractall", interrupted):
                with self.assertRaisesRegex(OSError, "interrupted extraction"):
                    remote.install_archive(archive, checksum, releases, "a" * 40)
            self.assertFalse((releases / checksum).exists())
            with patch.object(tarfile.TarFile, "extractall", original):
                installed = remote.install_archive(archive, checksum, releases, "a" * 40)
            self.assertEqual((installed / "agent-host").read_bytes(), b"release contents")
            self.assertEqual((installed / "COMMIT").read_text().strip(), "a" * 40)

            # Recover a partial directory left by the previous direct extraction flow.
            (installed / "COMMIT").unlink()
            (installed / "agent-host").unlink()
            (installed / "partial").write_text("unfinished")
            restored = remote.install_archive(archive, checksum, releases, "a" * 40)
            self.assertEqual((restored / "agent-host").read_bytes(), b"release contents")
            self.assertFalse((restored / "partial").exists())

    def test_interrupted_coding_extraction_can_retry(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            archive = root / "release.tar.gz"
            checksum = self.release_archive(archive)
            incoming = root / "incoming"
            incoming.mkdir()
            request = {"action": "coding_install", "host": {"runnerIncoming": str(incoming)},
                       "settings": {}, "fields": [str(archive), "original", checksum, "a" * 40]}
            original = tarfile.TarFile.extractall

            def interrupted(stream, destination, **kwargs):
                (Path(destination) / "partial").write_text("unfinished")
                raise OSError("interrupted extraction")

            with patch.object(tarfile.TarFile, "extractall", interrupted):
                with self.assertRaisesRegex(OSError, "interrupted extraction"):
                    remote.main(request)
            with patch.object(tarfile.TarFile, "extractall", original), \
                 patch.object(remote, "run", return_value="") as command:
                self.assertTrue(remote.main(request)["installed"])
                command.assert_called_once()
            self.assertEqual((incoming / "agent-host").read_bytes(), b"release contents")
            self.assertFalse((incoming / "partial").exists())

    def coding_host(self, root, services=None):
        current = root / "releases" / "new"
        (current / "agent-host").mkdir(parents=True)
        (current / "COMMIT").write_text("a" * 40 + "\n")
        (root / "releases" / "old").mkdir()
        link = root / "current"
        link.symlink_to(current)
        host = {"id": "kori", "role": "coding", "runnerCurrent": str(link),
                "runnerReleaseRoot": str(root / "releases"), "runnerIncoming": str(root / "incoming")}
        if services is not None:
            host["services"] = services
        return host

    def run_coding(self, host, action, fields, installed="a" * 40):
        calls = []

        def fake(argv, **kwargs):
            calls.append(argv)
            if argv[:2] == ["systemctl", "is-active"] and argv[-1] not in host.get(
                    "services", list(remote.CODING_SERVICES)):
                raise subprocess.CalledProcessError(3, argv)
            return ""
        with patch.object(remote, "run", side_effect=fake), \
                patch.object(remote, "installed_commit", return_value=installed):
            result = remote.main({"action": action, "host": host, "settings": {}, "fields": fields})
        return result, calls

    def test_two_coding_hosts_check_exactly_their_declared_services(self):
        commit = "a" * 40
        for services, expected, promote in (
                (None, ["agent-runner.service", "agent-runner-review.service"], ["--restart-review-drain"]),
                (["agent-runner.service"], ["agent-runner.service"], [])):
            with self.subTest(services=services), tempfile.TemporaryDirectory() as folder:
                root = Path(folder)
                host = self.coding_host(root, services)
                archive = root / "release.tar.gz"
                checksum = self.release_archive(archive)
                result, calls = self.run_coding(host, "coding_install", [str(archive), "o", checksum, commit])
                self.assertTrue(result["installed"])
                self.assertEqual([["sudo", "/usr/local/sbin/agent-runner-deploy", *promote]], calls)
                result, calls = self.run_coding(host, "coding_health", [commit])
                self.assertEqual({"healthy": True, "commit": commit}, result)
                self.assertEqual([["systemctl", "is-active", "--quiet", s] for s in expected], calls)
                previous = json.dumps({"agentHostRelease": str(root / "releases" / "old")})
                result, calls = self.run_coding(host, "rollback_coding", [previous])
                self.assertTrue(result["restored"])
                restart_review = ["sudo", "/usr/local/sbin/agent-runner-deploy", "restart-review"]
                self.assertEqual(services is None, restart_review in calls)
                self.assertEqual([["systemctl", "is-active", "--quiet", s] for s in expected],
                                 [c for c in calls if c[:2] == ["systemctl", "is-active"]])

    def test_coding_install_rejects_bad_services_before_touching_incoming(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            host = self.coding_host(root, ["agent-runner-review.service"])
            archive = root / "release.tar.gz"
            checksum = self.release_archive(archive)
            incoming = Path(host["runnerIncoming"])
            before = sorted(incoming.rglob("*")) if incoming.exists() else None
            with patch.object(remote, "run") as command, self.assertRaisesRegex(RuntimeError, "services"):
                remote.main({"action": "coding_install", "host": host, "settings": {},
                             "fields": [str(archive), "o", checksum, "a" * 40]})
            command.assert_not_called()
            self.assertEqual(before, sorted(incoming.rglob("*")) if incoming.exists() else None)

    def test_coding_health_failure_names_the_declared_service(self):
        with tempfile.TemporaryDirectory() as folder:
            host = self.coding_host(Path(folder), ["agent-runner.service"])
            with patch.object(remote, "installed_commit", return_value="a" * 40), \
                    patch.object(remote, "run", side_effect=subprocess.CalledProcessError(3, ["x"])) as command:
                with self.assertRaises(subprocess.CalledProcessError):
                    remote.main({"action": "coding_health", "host": host, "settings": {}, "fields": ["a" * 40]})
            command.assert_called_once_with(["systemctl", "is-active", "--quiet", "agent-runner.service"])

    def test_coding_services_must_include_the_runner_and_only_known_units(self):
        manifest = json.loads((ROOT / "manifest.example.json").read_text())
        deploy.validate(manifest)
        second = dict(next(h for h in manifest["hosts"] if h["role"] == "coding"),
                      id="kori", services=["agent-runner.service"])
        manifest["hosts"].append(second)
        deploy.validate(manifest)
        self.assertEqual(["coding", "kori"], [h["id"] for h in deploy.host_of(manifest, "coding")])
        for bad in (["agent-runner-review.service"], ["agent-runner.service", "ssh.service"], "agent-runner.service",
                    ["agent-runner.service", ["agent-runner-review.service"]],
                    ["agent-runner.service", {"unit": "x"}]):
            second["services"] = bad
            with self.subTest(bad=bad), self.assertRaisesRegex(deploy.DeployError, "services"):
                deploy.validate(manifest)
            with self.subTest(remote=bad), self.assertRaisesRegex(RuntimeError, "services"):
                remote.coding_services(second)

    def test_example_manifest_uses_repository_adapter_for_every_host_action(self):
        example = json.loads((ROOT / "manifest.example.json").read_text())
        commands = example["commands"]
        for name, value in commands.items():
            if name in ("preflight", "plan"):
                continue
            entries = value.values() if isinstance(value, dict) else [value]
            for entry in entries:
                self.assertEqual(entry[:4], ["python3", "{adapter}", "--config", "{manifest}"])
                self.assertNotIn("/path/to/local-adapter", entry)

    def test_ssh_sends_repository_remote_code_and_private_config(self):
        config = {"hosts": [], "images": {"api": "repo/api"}}
        host = {"id": "fake", "role": "server", "target": "fake-host"}
        with patch.object(adapter.subprocess, "run", return_value=subprocess.CompletedProcess([], 0, '{"drained":true}', '')) as called:
            self.assertEqual(adapter.remote(config, host, "drain", []), {"drained": True})
        argv = called.call_args.args[0]
        self.assertEqual(argv[0], "ssh")
        self.assertEqual(argv[-2], "fake-host")
        self.assertIn("remote_host.py", (ROOT / "remote_host.py").as_posix())
        request = json.loads(called.call_args.kwargs["input"])
        self.assertEqual(request["host"], host)
        self.assertEqual(request["settings"], config)

    def test_fake_ssh_executes_remote_adapter_without_a_host(self):
        with tempfile.TemporaryDirectory() as folder:
            fake = Path(folder) / "ssh"
            fake.write_text('#!/bin/bash\ncommand="${@: -1}"\nexec /bin/sh -c "$command"\n')
            fake.chmod(0o755)
            host = {"id": "fake", "role": "server", "target": "fake-host",
                    "admissionDrainCommand": ["/bin/true"]}
            with patch.dict(os.environ, {"PATH": folder + os.pathsep + os.environ["PATH"]}):
                self.assertEqual(adapter.remote({"hosts": [host]}, host, "drain", []), {"drained": True})

    def test_immutable_release_can_be_reused_after_blocked_preflight(self):
        commit = "a" * 40
        with tempfile.TemporaryDirectory() as folder:
            release = Path(folder) / commit / "agent_host.tar.gz"
            release.parent.mkdir()
            release.write_bytes(b"fake release")
            checksum = adapter.sha(release)
            (release.parent / "agent_host.sha256").write_text(checksum + "\n")
            result = adapter.build({"artifactDirectory": folder}, "build-agent-host", commit)
            self.assertEqual(result, {"commit": commit, "ref": str(release), "sha256": checksum})

    def test_interrupted_archive_build_can_retry(self):
        commit = "a" * 40
        with tempfile.TemporaryDirectory() as folder:
            base = Path(folder) / commit
            release = base / "agent_host.tar.gz"
            checksum = base / "agent_host.sha256"

            def publish(argv, **kwargs):
                output = Path(argv[argv.index("-o") + 1])
                output.mkdir()
                (output / "agent-host").write_bytes(b"release contents")

            original_add = tarfile.TarFile.add

            def interrupted(stream, *args, **kwargs):
                original_add(stream, *args, **kwargs)
                raise OSError("interrupted archive build")

            def source_fixture(repo, commit, target):
                import shutil
                shutil.copytree(ROOT.parent / "agent-host", target / "deploy/agent-host")
                (target / "scripts").mkdir()
                shutil.copy2(ROOT.parents[1] / "scripts/upgrade-agent-runner-deploy.sh", target / "scripts/upgrade-agent-runner-deploy.sh")

            config = {"artifactDirectory": folder, "repository": "/unused"}
            with patch.object(adapter, "exact_source", side_effect=source_fixture), patch.object(adapter, "run", side_effect=publish):
                with patch.object(tarfile.TarFile, "add", interrupted):
                    with self.assertRaisesRegex(OSError, "interrupted archive build"):
                        adapter.build(config, "build-agent-host", commit)
                self.assertFalse(release.exists())
                self.assertFalse(checksum.exists())
                self.assertEqual(list(base.iterdir()), [])

                # Recover an unfinished archive left by the previous direct-write flow.
                release.write_bytes(b"incomplete")
                result = adapter.build(config, "build-agent-host", commit)
                release.write_bytes(b"incomplete again")
                checksum.write_text("partial")
                result = adapter.build(config, "build-agent-host", commit)
            self.assertEqual(result["sha256"], adapter.sha(release))
            self.assertEqual(checksum.read_text().strip(), result["sha256"])
            with tarfile.open(release) as stream:
                self.assertEqual(stream.extractfile("agent-host").read(), b"release contents")
                self.assertIn("update-clis", stream.extractfile("deploy/agent-host/agent-runner-deploy").read().decode())
                self.assertIn("visudo", stream.extractfile("scripts/upgrade-agent-runner-deploy.sh").read().decode())

            release.write_bytes(b"changed after completion")
            with self.assertRaisesRegex(adapter.AdapterError, "no matching checksum"):
                adapter.build(config, "build-agent-host", commit)

    def test_transfer_refuses_a_changed_release_archive(self):
        with tempfile.TemporaryDirectory() as folder:
            archive = Path(folder) / "release.tar.gz"
            archive.write_bytes(b"changed")
            with patch.object(adapter, "run") as transfer:
                with self.assertRaisesRegex(adapter.AdapterError, "digest changed"):
                    adapter.copy_release({"target": "fake-host"}, str(archive), "a" * 64,
                                         "/tmp/fake.tar.gz")
            transfer.assert_not_called()

    def test_server_switch_and_rollback_restore_snapshot_fields(self):
        digest = "b" * 64
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            env = root / "server.env"
            engine = root / "engine.env"
            # The installed stack predates the new digest and gate variables.
            env.write_text("LEGACY_SETTING=1\n")
            engine.write_text("ORCHESTRATOR_ENGINE_IMAGE_REF=repo/engine@sha256:" + "a" * 64 + "\n")
            host = {"role": "server", "envFile": str(env), "engineEnvFile": str(engine),
                    "composeDir": str(root), "engineComposeDir": str(root), "healthUrl": "http://fake/health",
                    "gateSshHost": "new-gate", "composeProject": "agent-studio-website"}
            settings = {"images": {"api": "repo/api", "web": "repo/web"}}
            request = {"host": host, "settings": settings, "fields": [], "action": "snapshot"}
            old = {"api": "repo/api:old-tag", "frontend": "repo/web:old-tag"}
            ids = {"api": "sha256:" + "c" * 64, "frontend": "sha256:" + "d" * 64}
            running_env = "LEGACY_SETTING=1"

            def snapshot_run(argv, cwd=None):
                if argv[:2] == ["docker", "ps"]:
                    self.assertIn("label=com.docker.compose.project=agent-studio-website", argv)
                    return "api" if "label=com.docker.compose.service=api" in argv else "frontend"
                if "Config.Env" in argv[-2]:
                    return running_env
                if argv[:3] == ["docker", "image", "inspect"]:
                    if argv[-2] == "{{.Id}}":
                        return ids["api"] if argv[-1] == old["api"] else ids["frontend"]
                    repository = "repo/api" if argv[-1] == ids["api"] else "repo/web"
                    if argv[-1] in old.values():
                        repository = "repo/api" if argv[-1] == old["api"] else "repo/web"
                    return json.dumps([repository + "@sha256:" + "a" * 64])
                if ".Config.Image" in argv[-2]:
                    return old[argv[-1]]
                if ".Image" in argv[-2]:
                    return ids[argv[-1]]
                raise AssertionError(argv)
            for running_env in ("LEGACY_SETTING=1",
                                "LEGACY_SETTING=1\nRemoteGate__SshHost=\nRemoteGate__WorkerPath="):
                with self.subTest(running_env=running_env), patch.object(remote, "run", side_effect=snapshot_run):
                    before = remote.main(request)["value"]
                self.assertIsNone(before["gateSshHost"])
                self.assertIsNone(before["workerPath"])
            self.assertEqual(before["apiImage"], "repo/api:old-tag")
            self.assertEqual(before["apiDigest"], "a" * 64)
            self.assertEqual(before["apiImageId"], ids["api"])
            def fake_run(argv, cwd=None):
                if argv[:2] == ["docker", "inspect"] and ".Image" in argv[-2]:
                    return ids[argv[-1]]
                return ""
            with patch.object(remote, "run", side_effect=fake_run) as commands, \
                 patch.object(remote, "compose_ps", side_effect=lambda _dir, _env, service: service):
                request.update(action="server_switch", fields=[f"repo/api@sha256:{digest}",
                                                               f"repo/web@sha256:{digest}", "/new/worker"])
                self.assertTrue(remote.main(request)["switched"])
                self.assertEqual(remote.env_read(env)["STUDIO_GATE_WORKER_PATH"], "/new/worker")
                request.update(action="rollback_server", fields=[json.dumps(before)])
                self.assertTrue(remote.main(request)["restored"])
            pulls = [call.args[0][-1] for call in commands.call_args_list
                     if call.args[0][:2] == ["docker", "pull"]]
            self.assertIn("repo/api@sha256:" + "a" * 64, pulls)
            self.assertIn("repo/web@sha256:" + "a" * 64, pulls)
            self.assertEqual(remote.env_read(env)["STUDIO_API_DIGEST"], "a" * 64)
            self.assertNotIn("STUDIO_GATE_SSH_HOST", remote.env_read(env))
            self.assertNotIn("STUDIO_GATE_WORKER_PATH", remote.env_read(env))

    def test_engine_switch_and_rollback_restore_previous_image(self):
        with tempfile.TemporaryDirectory() as folder:
            env = Path(folder) / "engine.env"
            old = "repo/engine@sha256:" + "a" * 64
            new = "repo/engine@sha256:" + "b" * 64
            env.write_text("ORCHESTRATOR_ENGINE_IMAGE_REF=" + old + "\n")
            host = {"role": "engine", "engineEnvFile": str(env), "engineComposeDir": folder,
                    "engineComposeProject": "agent-studio-monolith-engine"}
            request = {"action": "snapshot", "host": host, "settings": {}, "fields": []}
            with patch.object(remote, "run", side_effect=lambda argv, cwd=None:
                              "engine-container" if argv[:2] == ["docker", "ps"] else old):
                previous = remote.main(request)["value"]
            with patch.object(remote, "run", side_effect=lambda argv, cwd=None:
                              "healthy" if "State.Health.Status" in argv[-2] else old), \
                 patch.object(remote, "compose_ps", return_value="engine-container"):
                request.update(action="engine_switch", fields=[new])
                remote.main(request)
                self.assertEqual(remote.env_read(env)["ORCHESTRATOR_ENGINE_IMAGE_REF"], new)
                request.update(action="rollback_engine", fields=[json.dumps(previous)])
                self.assertTrue(remote.main(request)["restored"])
            self.assertEqual(remote.env_read(env)["ORCHESTRATOR_ENGINE_IMAGE_REF"], old)

    def test_tagged_server_snapshot_refuses_unresolved_running_digest(self):
        with patch.object(remote, "run", side_effect=["repo/api:old-tag", "sha256:" + "c" * 64,
                                                        "sha256:" + "c" * 64,
                                                        json.dumps(["other/api@sha256:" + "a" * 64])]):
            with self.assertRaisesRegex(RuntimeError, "needs one digest for repo/api"):
                remote.running_image("api-container", "repo/api")

    def test_tagged_server_snapshot_resolves_the_original_tag_before_the_image_id(self):
        image_id = "sha256:" + "c" * 64
        digest = "a" * 64

        def observed(argv, cwd=None):
            if argv[-2] == "{{.Config.Image}}":
                return "repo/api:prior"
            if argv[-2] in ("{{.Image}}", "{{.Id}}"):
                return image_id
            if argv[-2] == "{{json .RepoDigests}}":
                self.assertEqual(argv[-1], "repo/api:prior")
                return json.dumps([f"repo/api@sha256:{digest}"])
            raise AssertionError(argv)

        with patch.object(remote, "run", side_effect=observed):
            self.assertEqual(remote.running_image("api", "repo/api")["digest"], digest)

    def test_snapshot_refuses_missing_or_ambiguous_running_compose_service(self):
        for containers in ("", "first\nsecond"):
            with self.subTest(containers=containers), patch.object(remote, "run", return_value=containers) as command:
                with self.assertRaisesRegex(RuntimeError, "expected one running api container"):
                    remote.running_compose_service("agent-studio-website", "api")
                self.assertEqual(command.call_args.args[0][:2], ["docker", "ps"])

    def test_review_recreate_refuses_busy_host_before_changing_image(self):
        with tempfile.TemporaryDirectory() as folder:
            env = Path(folder) / "review.env"
            env.write_text("REVIEW_IMAGE_REF=old\n")
            host = {"role": "review", "reviewDrainCommand": ["fake-drain"],
                    "reviewIdleCommand": ["fake-idle"], "reviewEnvFile": str(env)}
            request = {"action": "review_recreate", "host": host, "settings": {},
                       "fields": ["repo/review@sha256:" + "b" * 64, "plan", "a" * 64]}
            with patch.object(remote, "run", side_effect=["", '{"idle":false}']):
                with self.assertRaisesRegex(RuntimeError, "busy"):
                    remote.main(request)
            self.assertEqual(remote.env_read(env)["REVIEW_IMAGE_REF"], "old")

    def test_review_cli_pins_match_server_targets_and_exact_sudo_rule(self):
        repository = ROOT.parents[1]
        targets = json.loads((repository / "task-server/appsettings.json").read_text())["TaskServer"]
        codex, claude = targets["CodexCliTargetVersion"], targets["ClaudeCliTargetVersion"]
        recipe = remote.review_dockerfile("old-base@sha256:" + "a" * 64, "b" * 40, "plan", "release", "now")
        self.assertIn(f"@openai/codex@{codex}", recipe)
        self.assertIn(f"@anthropic-ai/claude-code@{claude}", recipe)
        sudoers = (repository / "deploy/agent-host/sudoers.d/agent-runner").read_text()
        self.assertIn(f"update-clis {codex} {claude}", sudoers)

    def test_review_build_stamps_the_release_identity_into_the_image(self):
        commit = "3d61e8b0c4ab" + "0" * 28
        agent_sha = "b" * 64
        base = "registry.example/review-base@sha256:" + "c" * 64
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            release = root / "releases" / agent_sha
            release.mkdir(parents=True)
            (release / "COMMIT").write_text(commit + "\n")
            (release / "agent-host").write_text("binary")
            host = {"id": "review", "runnerReleaseRoot": str(root / "releases"), "reviewBaseImage": base,
                    "reviewImageRepository": "registry.example/review"}
            seen = {}

            def fake_run(argv, cwd=None):
                seen["dockerfile"] = (Path(cwd) / "Dockerfile").read_text()
                (Path(cwd) / "metadata.json").write_text(json.dumps({"containerimage.digest": "sha256:" + "d" * 64}))
                return ""

            request = {"action": "review_build", "host": host, "settings": {},
                       "fields": [commit, agent_sha, "2026-11-09T10:12:03.456789Z"]}
            with patch.object(remote, "run", fake_run):
                result = remote.main(request)
                dockerfile = seen["dockerfile"]
                self.assertEqual(result["planDigest"], remote.main(request)["planDigest"])
                with patch.object(remote, "CODEX_CLI_VERSION", "0.166.0"):
                    self.assertNotEqual(result["planDigest"], remote.main(request)["planDigest"])
        self.assertEqual(result["releaseId"], "20261109T101203Z-review-3d61e8b0c4ab")
        self.assertEqual(result["builtAt"], "2026-11-09T10:12:03Z")
        self.assertIn("RUNNER_RELEASE_ID=20261109T101203Z-review-3d61e8b0c4ab", dockerfile)
        self.assertIn(f"RUNNER_RELEASE_COMMIT={commit}", dockerfile)
        self.assertIn("RUNNER_RELEASE_BUILT_AT=2026-11-09T10:12:03Z", dockerfile)
        self.assertIn(f"org.agent-studio.review-plan={result['planDigest']}", dockerfile)
        self.assertIn("npm install --global @openai/codex@0.172.0 @anthropic-ai/claude-code@2.1.332", dockerfile)
        self.assertIn("USER root\nRUN npm install", dockerfile)
        self.assertIn("USER agent\nCOPY", dockerfile)



class QuietPointTests(unittest.TestCase):
    """AGT-3647: the deploy waits for a quiet point before the window opens."""

    NOW = deploy.dt.datetime(2026, 11, 9, 18, 0, tzinfo=deploy.dt.timezone.utc)
    POLICY = dict(deploy.QUIET_DEFAULTS, batchExpectedMinutes=40)

    def blockers(self, work=None, hosts=None):
        work = work or {"formedBatches": [], "runningGates": [], "flights": [], "pendingPushes": []}
        return deploy.quiet_blockers(work, hosts or {}, self.NOW, self.POLICY)

    def flight(self, phase, minutes_ago):
        started = (self.NOW - deploy.dt.timedelta(minutes=minutes_ago)).isoformat().replace("+00:00", "Z")
        return {"formedBatches": ["P/b1"], "runningGates": ["P/T-1"], "pendingPushes": [],
                "flights": [{"id": "P/b1", "phase": phase, "startedAtUtc": started}]}

    def test_a_running_review_on_a_drained_host_blocks_and_coding_work_does_not(self):
        hosts = {"kori": [{"running": [{"kind": "review", "taskKey": "AGT-3591"}]}],
                 "runner-01": [{"running": [{"kind": "coding", "taskKey": "AGT-3600"}]}]}
        self.assertEqual(self.blockers(hosts=hosts), ["review-running kori/AGT-3591"])

    def test_a_batch_blocks_only_in_its_first_and_last_minutes(self):
        self.assertEqual(self.blockers(self.flight("assembling", 0)), ["batch-starting P/b1"])
        self.assertEqual(self.blockers(self.flight("running", 2)), ["batch-starting P/b1"])
        self.assertEqual(self.blockers(self.flight("running", 20)), [])
        self.assertEqual(self.blockers(self.flight("running", 38)), ["batch-finishing P/b1"])
        self.assertEqual(self.blockers(self.flight("publishing", 20)), ["batch-finishing P/b1"])

    def test_a_pending_push_blocks(self):
        work = {"formedBatches": [], "runningGates": [], "flights": [],
                "pendingPushes": [{"jobId": "P/AGT-3584"}]}
        self.assertEqual(self.blockers(work), ["pending-push P/AGT-3584"])

    def test_work_state_without_flight_facts_keeps_the_strict_rule(self):
        work = {"formedBatches": ["P/b1"], "runningGates": []}
        self.assertEqual(len(self.blockers(work)), 1)
        self.assertIn("running gates block deployment", self.blockers(work)[0])

    def test_adapter_reads_flight_start_and_pending_pushes_from_triage(self):
        triage = {"projects": [{"project": "P", "flights": [{"batchId": "b1", "phase": "running", "state": {
            "runs": [{"startedAtUtc": "2026-11-09T17:40:00Z", "finishedAtUtc": None}]}}],
            "members": [{"taskKey": "T-1", "status": "in-batch"}],
            "pendingPushes": [{"jobId": "T-2", "sinceUtc": "2026-11-09T17:59:00Z"}]}]}
        work = adapter.work_state(triage)
        self.assertEqual(work["flights"], [{"id": "P/b1", "phase": "running", "startedAtUtc": "2026-11-09T17:40:00Z"}])
        self.assertEqual(work["runningGates"], ["P/T-1"])
        self.assertEqual(work["pendingPushes"], [{"jobId": "P/T-2", "sinceUtc": "2026-11-09T17:59:00Z"}])


if __name__ == "__main__":
    unittest.main()
