"""Fake-host checks for the repository-owned networked adapter."""

import io
import json
import os
from pathlib import Path
import shlex
import subprocess
import sys
import tarfile
import tempfile
import unittest
import zipfile
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]


sys.path.insert(0, str(ROOT))

import deploy
import host_adapter as adapter
import remote_host as remote


def rendered_stack(env_file, generation=None, catalog_mode=True):
    env = remote.env_read(env_file)
    catalog = {"type": "bind", "read_only": catalog_mode, "target": remote.CATALOG_MOUNT,
               "source": str(Path(env["STUDIO_DATA_DIR"]) / remote.CATALOG_DIRECTORY)}
    return json.dumps({"services": {
        "api": {"environment": {"ServingGeneration__Requested": generation or env.get("STUDIO_SERVING_GENERATION"),
                                "RuntimeCompatibility__ArtifactRoot": remote.CATALOG_MOUNT},
                "volumes": [catalog],
                "image": f"{env.get('STUDIO_API_IMAGE_REPOSITORY')}@sha256:{env.get('STUDIO_API_DIGEST')}"},
        "frontend": {"image": f"{env.get('STUDIO_WEB_IMAGE_REPOSITORY')}@sha256:{env.get('STUDIO_WEB_DIGEST')}",
                     "volumes": [{"type": "bind", "read_only": True, "target": "/srv/retained",
                                  "source": str(Path(env["STUDIO_DATA_DIR"]) / "web-assets" / env[remote.WEB_ASSET_PATH])}]},
    }})


def retain_fixture(root, staged, release):
    names = remote.copy_web_assets(root, staged, release)
    remote.record_web_releases(root, [(release, names)])
    return names


def make_snapshot(_directory, _env, _retained, snapshot, _image):
    snapshot.mkdir(parents=True)
    return "files"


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
                    remote.switch_server(host, "old-image", "web-image", {"STUDIO_API_DIGEST": "replacement"})
                docker.assert_not_called()
            self.assertEqual(f"STUDIO_DATA_DIR={folder}\n", env.read_text())

    def test_managed_rollback_replaces_api_then_frontend_with_verified_generation(self):
        with tempfile.TemporaryDirectory() as folder:
            env = Path(folder) / ".env"
            original = f"STUDIO_DATA_DIR={folder}\nSTUDIO_SERVING_GENERATION=4\n"
            env.write_text(original)
            host = {"envFile": str(env), "composeDir": folder}

            def compose_command(argv, cwd, timeout=None):
                if argv[4] == "config":
                    self.assertEqual(original, env.read_text())
                    candidate = remote.env_read(argv[3])
                    self.assertEqual("previous-digest", candidate["STUDIO_API_DIGEST"])
                    return rendered_stack(argv[3])
                self.assertEqual(str(env), argv[3])
                self.assertEqual("5", remote.env_read(env)["STUDIO_SERVING_GENERATION"])
                return ""

            with patch.object(remote, "verify_serving_candidate", return_value=5) as verify, \
                    patch.object(remote, "verify_edge_proxy"), \
                    patch.object(remote, "stage_switch_web_assets", side_effect=make_snapshot) as stage, \
                    patch.object(remote, "run", side_effect=compose_command) as docker:
                remote.switch_server(host, "previous-release", "web-image", {"STUDIO_API_DIGEST": "previous-digest"})
            verify.assert_called_once_with("previous-release", Path(folder) / "workspace", Path(folder) / "home")
            retained = Path(folder) / "web-assets"
            snapshot = (retained / remote.env_read(env)[remote.WEB_ASSET_PATH]).parent
            stage.assert_called_once_with(folder, str(env), retained, snapshot, "web-image")
            api, frontend = docker.call_args_list[1:]
            self.assertEqual(["up", "up"], [call.args[0][4] for call in (api, frontend)])
            self.assertEqual(["--timeout", "10", "--wait", "--wait-timeout", "60", "api"], api.args[0][-6:])
            self.assertEqual(remote.API_SWITCH_SECONDS, api.kwargs["timeout"])
            self.assertEqual(["--wait", "--wait-timeout", "60", "frontend"], frontend.args[0][-4:])

    def test_wrong_rendered_generation_leaves_owner_and_environment_untouched(self):
        with tempfile.TemporaryDirectory() as folder:
            env = Path(folder) / ".env"
            original = f"STUDIO_DATA_DIR={folder}\nSTUDIO_SERVING_GENERATION=4\n"
            env.write_text(original)
            host = {"envFile": str(env), "composeDir": folder}
            rendered = {"services": {"api": {"environment": {"ServingGeneration__Requested": "4"}}}}
            with patch.object(remote, "verify_serving_candidate", return_value=5), \
                    patch.object(remote, "stage_switch_web_assets") as stage, \
                    patch.object(remote, "run", return_value=json.dumps(rendered)) as docker:
                with self.assertRaisesRegex(RuntimeError, "verified serving generation"):
                    remote.switch_server(host, "incoming", "web-image", {"STUDIO_API_DIGEST": "incoming-digest"})
                docker.assert_called_once()
                self.assertEqual("config", docker.call_args.args[0][4])
                stage.assert_not_called()
            self.assertEqual(original, env.read_text())
            self.assertEqual([], list(Path(folder).glob(".networked-env-*")))

    def test_switch_refuses_a_compose_file_without_the_read_only_catalog_mount(self):
        with tempfile.TemporaryDirectory() as folder:
            env = Path(folder) / ".env"
            original = f"STUDIO_DATA_DIR={folder}\n"
            env.write_text(original)
            host = {"envFile": str(env), "composeDir": folder}
            with patch.object(remote, "stage_switch_web_assets") as stage, \
                    patch.object(remote, "run", side_effect=lambda argv, **_: rendered_stack(argv[3], catalog_mode=False)):
                with self.assertRaisesRegex(RuntimeError, "runtime compatibility catalog read-only"):
                    remote.switch_server(host, "incoming", "web-image", {"STUDIO_API_DIGEST": "incoming-digest"})
                stage.assert_not_called()
            self.assertEqual(original, env.read_text())

    def test_switch_rejects_an_old_edge_or_stale_live_routing_before_staging(self):
        for version, routing, message in (
                ("v2.10.2", {}, "Caddy 2.11.2"),
                ("v2.11.2", {"handler": "reverse_proxy", "upstreams": [{"dial": "frontend:8080"}]},
                 "direct API retry configuration")):
            with self.subTest(version=version), tempfile.TemporaryDirectory() as folder:
                env = Path(folder) / ".env"
                original = f"STUDIO_DATA_DIR={folder}\n"
                env.write_text(original)
                host = {"envFile": str(env), "composeDir": folder}

                def fake_run(argv, cwd=None, timeout=None):
                    if argv[4] == "config":
                        return rendered_stack(argv[3])
                    if argv[3:5] == ["caddy", "version"]:
                        return version
                    if argv[3] == "wget":
                        return json.dumps({"routes": [{"handle": [routing]}]})
                    raise AssertionError(argv)

                with patch.object(remote, "compose_ps", return_value="edge"), \
                        patch.object(remote, "stage_switch_web_assets") as stage, \
                        patch.object(remote, "run", side_effect=fake_run):
                    with self.assertRaisesRegex(RuntimeError, message):
                        remote.switch_server(host, "api", "web", {})
                    stage.assert_not_called()
                self.assertEqual(original, env.read_text())

    def test_running_edge_direct_api_retry_config_is_accepted(self):
        hold = {"handler": "reverse_proxy", "upstreams": [{"dial": "api:5031"}],
                "load_balancing": {"try_duration": remote.EDGE_HOLD_SECONDS * 1_000_000_000}}
        with patch.object(remote, "compose_ps", return_value="edge"), \
                patch.object(remote, "run", side_effect=["v2.11.2 h1:hash",
                    json.dumps({"srv0": {"routes": [{"handle": [{"handler": "subroute", "routes": [
                        {"handle": [hold]},
                    ]}]}]}})]):
            remote.verify_edge_proxy("/stack", "/stack/.env")

    def test_overlapping_switch_is_refused_through_successor_activation(self):
        with tempfile.TemporaryDirectory() as folder:
            env = Path(folder) / ".env"
            env.write_text(f"STUDIO_DATA_DIR={folder}\nSTUDIO_SERVING_GENERATION=4\n")
            host = {"envFile": str(env), "composeDir": folder}
            def try_overlapping_switch():
                with self.assertRaisesRegex(RuntimeError, "another server switch is in progress"):
                    remote.switch_server(host, "contender", "web-image", {"STUDIO_API_DIGEST": "contender-digest"})

            def verify_candidate(image, workspace, home):
                if image == "successor":
                    try_overlapping_switch()
                return 5

            def compose_command(argv, cwd, timeout=None):
                if argv[4] == "config":
                    return rendered_stack(argv[3])
                if argv[4] == "up" and remote.env_read(env)["STUDIO_API_DIGEST"] == "successor-digest":
                    try_overlapping_switch()
                return ""

            with patch.object(remote, "verify_serving_candidate", side_effect=verify_candidate) as verify, \
                    patch.object(remote, "verify_edge_proxy"), \
                    patch.object(remote, "stage_switch_web_assets", side_effect=make_snapshot), \
                    patch.object(remote, "run", side_effect=compose_command) as docker:
                remote.switch_server(host, "successor", "web-image", {"STUDIO_API_DIGEST": "successor-digest"})
            verify.assert_called_once()
            self.assertEqual(["config", "up", "up"], [call.args[0][4] for call in docker.call_args_list])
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
        self.assertEqual(deploy.RUNTIME_READERS, commands["runtime_readers"])
        for name, value in commands.items():
            if name in ("preflight", "plan", "runtime_readers"):
                continue
            entries = value.values() if isinstance(value, dict) else [value]
            for entry in entries:
                self.assertEqual(entry[:4], ["python3", "{adapter}", "--config", "{manifest}"])
                self.assertNotIn("/path/to/local-adapter", entry)

    def test_ssh_sends_repository_remote_code_and_private_config(self):
        config = {"hosts": [], "images": {"api": "repo/api"}}
        host = {"id": "fake", "role": "server", "target": "fake-host"}
        evidence = {"sha256": adapter.sha(ROOT / "remote_host.py"), "capability": adapter.REMOTE_CAPABILITY,
                    "executable": "/usr/bin/python3", "version": "3.12"}
        reply = json.dumps({"drained": True, "remoteHelper": evidence})
        with patch.object(adapter.subprocess, "run", return_value=subprocess.CompletedProcess([], 0, reply, "")) as called:
            self.assertEqual(adapter.remote(config, host, "drain", [])["remoteHelper"], evidence)
        argv = called.call_args.args[0]
        self.assertEqual(argv[0], "ssh")
        self.assertEqual(argv[-2], "fake-host")
        self.assertIn("remote_host.py", (ROOT / "remote_host.py").as_posix())
        request = json.loads(called.call_args.kwargs["input"])
        self.assertEqual(request["host"], host)
        self.assertEqual(request["settings"], config)

    def test_prod_remote_configuration_carries_only_the_gate_flag(self):
        config = {"hosts": [], "images": {}, "prodPromotion": {"tokenFile": "/private/token",
                                                               "devJournal": "/private/dev"}}
        host = {"id": "server", "role": "server", "target": "fake"}
        evidence = {"sha256": adapter.sha(ROOT / "remote_host.py"), "capability": adapter.REMOTE_CAPABILITY,
                    "executable": "/usr/bin/python3", "version": "3.12"}
        reply = json.dumps({"prepared": True, "remoteHelper": evidence})
        with patch.object(adapter.subprocess, "run", return_value=subprocess.CompletedProcess([], 0, reply, "")) as called:
            adapter.remote(config, host, "prepare_images", [])
        settings = json.loads(called.call_args.kwargs["input"])["settings"]
        self.assertIs(settings["prodPromotion"], True)
        self.assertNotIn("/private/token", json.dumps(settings))

    def test_prod_prepares_all_four_exact_images_and_previous_digests(self):
        keys = ("api", "web", *remote.OPERATIONS_SERVICES)
        config = {"artifactRegistry": "registry.example", "prodPromotion": True,
                  "images": {key: "registry.example/studio/" + key for key in keys}}
        prior = {key + "Digest": "a" * 64 for key in keys}
        prior.update({key + "ImageId": "sha256:" + "b" * 64 for key in keys})
        spec = {"previous": prior, "commit": "d" * 40,
                **{key: repo + "@sha256:" + "c" * 64 for key, repo in config["images"].items()}}
        with patch.object(remote, "stage_image", return_value="b" * 64) as staged, \
                patch.object(remote, "verify_image") as verified:
            self.assertTrue(remote.prepare_images({"role": "server"}, config, spec)["prepared"])
        self.assertEqual(4, verified.call_count)
        self.assertEqual(8, staged.call_count)
        fence = {"apiImage": spec["api"], "webImage": spec["web"],
                 "operationsImages": {key: spec[key] for key in remote.OPERATIONS_SERVICES},
                 "workerPath": "/worker", "owner": "deploy", "commit": spec["commit"]}
        settings = remote.candidate_settings({"gateSshHost": "gate"}, fence)
        self.assertEqual("c" * 64, settings["STUDIO_OPERATIONS_SERVER_DIGEST"])
        self.assertEqual("c" * 64, settings["STUDIO_OPERATIONS_AGENT_DIGEST"])
        self.assertEqual(config["images"]["operations-agent"], settings["STUDIO_OPERATIONS_AGENT_IMAGE_REPOSITORY"])

    def test_fake_ssh_executes_remote_adapter_without_a_host(self):
        with tempfile.TemporaryDirectory() as folder:
            fake = Path(folder) / "ssh"
            fake.write_text('#!/bin/bash\ncommand="${@: -1}"\nexec /bin/sh -c "$command"\n')
            fake.chmod(0o755)
            host = {"id": "fake", "role": "server", "target": "fake-host",
                    "admissionDrainCommand": ["/bin/true"]}
            with patch.dict(os.environ, {"PATH": folder + os.pathsep + os.environ["PATH"]}):
                result = adapter.remote({"hosts": [host]}, host, "drain", [])
                self.assertTrue(result["drained"])
                self.assertEqual(result["remoteHelper"]["sha256"], adapter.sha(ROOT / "remote_host.py"))

    def test_bound_adapter_survives_source_replacement_and_checks_its_snapshot(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            source = root / "source"
            source.mkdir()
            bound = root / "bound"
            bound.mkdir()
            for name in ("host_adapter.py", "remote_host.py", "artifact_retry.py", "deploy_proof.py"):
                (source / name).write_bytes((ROOT / name).read_bytes())
            manifest = {"commands": {"drain": ["python3", "{adapter}", "drain"]}}
            with patch.object(deploy, "ADAPTER_ROOT", source):
                deploy.bind_adapter(manifest, bound)
            original = manifest["_scriptBindings"]["remote_host.py"]
            (source / "remote_host.py").write_text("unexpected replacement")
            executable = deploy.command(manifest, "drain")[1]
            self.assertEqual(adapter.sha(Path(executable).with_name("remote_host.py")), original)

            (bound / "remote_host.py").write_text("unexpected replacement")
            with patch.object(adapter, "__file__", executable), patch.object(adapter.subprocess, "run") as ssh:
                with self.assertRaisesRegex(adapter.AdapterError, "deployment binding"):
                    adapter.remote({}, {"target": "fixture"}, "drain", [])
                ssh.assert_not_called()

    def test_remote_bootstrap_refuses_a_missing_capability_or_mismatched_digest(self):
        host = {"id": "fake", "target": "fake-host"}
        run = subprocess.run
        for change, expected in (("capability", "lacks python-tar-data-filter-v1"),
                                 ("digest", "remote helper digest mismatch")):
            def ssh(argv, **kwargs):
                invocation = shlex.split(argv[-1])
                if change == "capability":
                    invocation[2] = "import tarfile; del tarfile.data_filter\n" + invocation[2]
                else:
                    invocation[-1] = "0" * 64
                return run(invocation, **kwargs)

            with self.subTest(change=change), patch.object(adapter.subprocess, "run", side_effect=ssh):
                with self.assertRaisesRegex(adapter.AdapterError, expected):
                    adapter.remote({}, host, "drain", [])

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
                shutil.copytree(ROOT.parent / "agy", target / "deploy/agy")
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
                self.assertEqual(stream.extractfile("deploy/agy/agy-release.json").read(),
                                 (ROOT.parent / "agy/agy-release.json").read_bytes())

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

    def test_retained_web_assets_keep_open_tab_bundles_and_prune_old_releases(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder) / "web-assets"

            def release(name, chunk):
                staged = Path(folder) / f"stage-{name}"
                (staged / "media").mkdir(parents=True, exist_ok=True)
                (staged / "index.html").write_text(f"shell {name}")
                (staged / f"chunk-{chunk}.js").write_text(f"chunk {name}")
                (staged / "media" / "logo.svg").write_text("shared logo")
                return retain_fixture(root, staged, name * 12)

            self.assertEqual(["chunk-old.js", "media/logo.svg"], release("a", "old"))
            release("b", "new")
            files = root / "files"
            # The serving shell is never retained; both bundles answer open tabs.
            self.assertFalse((files / "index.html").exists())
            self.assertEqual("chunk a", (files / "chunk-old.js").read_text())
            self.assertEqual("chunk b", (files / "chunk-new.js").read_text())
            self.assertEqual("shared logo", (files / "media" / "logo.svg").read_text())
            self.assertEqual(0o644, (files / "chunk-new.js").stat().st_mode & 0o777)
            release("c", "c")
            release("d", "d")
            self.assertFalse((files / "chunk-old.js").exists())
            self.assertEqual({"chunk-new.js", "chunk-c.js", "chunk-d.js", "media/logo.svg"},
                             {p.relative_to(files).as_posix() for p in files.rglob("*") if p.is_file()})
            self.assertEqual({"b" * 12, "c" * 12, "d" * 12}, {p.stem for p in (root / "releases").glob("*.json")})
            # Restaging the serving release makes it newest again instead of dropping it.
            release("b", "new")
            release("e", "e")
            self.assertTrue((files / "chunk-new.js").exists())
            self.assertFalse((files / "chunk-c.js").exists())

    def test_rejected_compose_config_does_not_stage_assets(self):
        self.check_asset_switch(rejected="generation")

    def test_running_bundle_cannot_shadow_legacy_claimed_bytes(self):
        self.check_asset_switch(rejected="running collision")

    def test_candidate_bundle_cannot_shadow_running_bytes(self):
        self.check_asset_switch(rejected="candidate collision")

    def test_successful_switch_isolates_both_mounts_and_claims_identical_shared_bytes(self):
        self.check_asset_switch()

    def test_failed_api_switch_keeps_serving_mount_and_retry_uses_its_manifests(self):
        self.check_asset_switch(rejected="api timeout")

    def test_rollback_restores_releases_pruned_by_failed_frontend_replacement(self):
        with tempfile.TemporaryDirectory() as folder:
            data = Path(folder)
            env = data / ".env"
            retained = data / "web-assets"
            live = retained / "snapshots" / ("a" * 32)
            env.write_text(f"STUDIO_DATA_DIR={data}\n"
                           f"{remote.WEB_ASSET_PATH}={live.relative_to(retained)}/files\n")
            for name in "abc":
                bundle = data / f"bundle-{name}"
                bundle.mkdir()
                (bundle / f"chunk-{name}.js").write_text(name)
                retain_fixture(live, bundle, name * 64)
            host = {"envFile": str(env), "composeDir": folder, "healthUrl": "http://fake/health"}
            images = {"api": "registry.example/api", "web": "registry.example/web"}
            mounted, web_release, api_release = live / "files", "c", "c"
            fail_frontend = True
            frontend_healthy = True

            def fake_run(argv, cwd=None, timeout=None):
                nonlocal mounted, web_release, api_release, frontend_healthy
                if argv[:2] == ["docker", "inspect"]:
                    if argv[3] == "{{json .Mounts}}":
                        return json.dumps([{"Destination": "/srv/retained", "Source": str(mounted)}])
                    if argv[3] == "{{.State.Health.Status}}":
                        return "healthy" if argv[-1] != "frontend" or frontend_healthy else "unhealthy"
                    return "sha256:" + (web_release if argv[-1] == "frontend" else api_release) * 64
                if argv[:3] == ["docker", "image", "inspect"]:
                    return "sha256:" + argv[-1][-64:]
                if argv[:2] == ["docker", "create"]:
                    return argv[-1][-1]
                if argv[:2] == ["docker", "cp"]:
                    source = argv[2].split(":")[0]
                    name = web_release if source == "frontend" else source
                    (Path(argv[3]) / f"chunk-{name}.js").write_text(name)
                    return ""
                if argv[:2] == ["docker", "compose"]:
                    if argv[4] == "config":
                        return rendered_stack(argv[3])
                    config = remote.env_read(argv[3])
                    if argv[-1] == "api":
                        api_release = config["STUDIO_API_DIGEST"][0]
                    else:
                        mounted = retained / config[remote.WEB_ASSET_PATH]
                        web_release = config["STUDIO_WEB_DIGEST"][0]
                        frontend_healthy = not fail_frontend
                        if fail_frontend:
                            raise RuntimeError("frontend unhealthy")
                    return ""
                if argv[:2] == ["docker", "pull"] or argv[0] == "curl":
                    return ""
                raise AssertionError(argv)

            previous = {"apiDigest": "c" * 64, "webDigest": "c" * 64,
                        "apiImageId": "sha256:" + "c" * 64, "webImageId": "sha256:" + "c" * 64,
                        "gateSshHost": None, "workerPath": None}
            fence = {"owner": "deploy-d", "deadlineUtc": 150, "expiresUtc": 300, "previous": previous}
            request = {"action": "rollback_server", "host": host,
                       "settings": {"images": images, "artifactRegistry": "registry.example"},
                       "fields": [json.dumps(previous), json.dumps(fence)]}
            with patch.object(remote, "verify_edge_proxy"), \
                    patch.object(remote.time, "time", return_value=200), \
                    patch.object(remote, "owns_candidate", return_value=True), \
                    patch.object(remote, "running_images_allow_restore", return_value=True), \
                    patch.object(remote, "compose_ps", side_effect=lambda *args, **kwargs: args[2]), \
                    patch.object(remote, "run", side_effect=fake_run), \
                    patch.object(remote.subprocess, "run"):
                with self.assertRaisesRegex(RuntimeError, "frontend unhealthy"):
                    remote.switch_server(host, "repo/api", "repo/web@sha256:" + "d" * 64,
                                         {"STUDIO_API_DIGEST": "d" * 64, "STUDIO_WEB_DIGEST": "d" * 64})
                self.assertFalse((mounted / "chunk-a.js").exists())
                self.assertTrue((live / "files" / "chunk-a.js").is_file())
                with self.assertRaisesRegex(RuntimeError, "frontend unhealthy"):
                    remote.main(request)
                self.assertEqual("a", (mounted / "chunk-a.js").read_text())
                self.assertTrue((live / "files" / "chunk-a.js").is_file())
                fail_frontend = False
                self.assertTrue(remote.main(request)["restored"])
                self.assertEqual("a", (mounted / "chunk-a.js").read_text())
                self.assertEqual({"chunk-a.js", "chunk-b.js", "chunk-c.js"},
                                 {path.name for path in mounted.iterdir()})
                self.assertEqual([mounted.parent], list((retained / "snapshots").iterdir()))
                self.assertNotIn(remote.WEB_ASSET_BASE_PATH, remote.env_read(env))

    def check_asset_switch(self, rejected=None):
        with tempfile.TemporaryDirectory() as folder:
            env = Path(folder) / ".env"
            original = f"STUDIO_DATA_DIR={folder}\nSTUDIO_SERVING_GENERATION=4\n"
            env.write_text(original)
            host = {"envFile": str(env), "composeDir": folder}
            root = Path(folder) / "web-assets"
            live = root / "files"
            for name in "abc":
                staged = Path(folder) / f"stage-{name}"
                staged.mkdir()
                (staged / f"chunk-{name}.js").write_text(name)
                (staged / "favicon.svg").write_text("original")
                retain_fixture(root, staged, name * 12)
            (live / "stray.js").write_text("legacy unclaimed")
            calls = []

            def fake_run(argv, cwd=None, timeout=None):
                if argv[:2] == ["docker", "inspect"]:
                    if argv[3] == "{{json .Mounts}}":
                        return json.dumps([{"Destination": "/srv/retained", "Source": str(live)}])
                    return "sha256:" + "c" * 12
                if argv[:3] == ["docker", "image", "inspect"]:
                    return "sha256:" + "d" * 12
                if argv[:2] == ["docker", "create"]:
                    return "created"
                if argv[:2] == ["docker", "cp"]:
                    calls.append(argv[2])
                    running = argv[2].startswith("running:")
                    collision = rejected == ("running collision" if running else "candidate collision")
                    (Path(argv[3]) / "favicon.svg").write_text("collision" if collision else "original")
                    (Path(argv[3]) / ("chunk-c.js" if running else "chunk-d.js")).write_text("c" if running else "d")
                    return ""
                if argv[4] == "config":
                    return rendered_stack(argv[3], "4" if rejected == "generation" else None)
                calls.append(argv[-1])
                self.assertFalse((live / "chunk-d.js").exists())
                if rejected == "api timeout":
                    raise subprocess.TimeoutExpired(argv, timeout)
                return ""

            def switch():
                remote.switch_server(host, "incoming", "web-image", {"STUDIO_API_DIGEST": "x"})

            with patch.object(remote, "verify_serving_candidate", return_value=5), \
                    patch.object(remote, "verify_edge_proxy"), \
                    patch.object(remote, "compose_ps", return_value="running"), \
                    patch.object(remote, "run", side_effect=fake_run), \
                    patch.object(remote.subprocess, "run"):
                if rejected == "api timeout":
                    with self.assertRaises(subprocess.TimeoutExpired):
                        switch()
                    self.assertEqual("api", calls[-1])
                    self.assertNotIn("frontend", calls)
                    abandoned = root / remote.env_read(env)[remote.WEB_ASSET_PATH]
                    (abandoned / "favicon.svg").unlink()
                    (abandoned / "favicon.svg").write_text("foreign")
                    rejected = None
                if rejected:
                    with self.assertRaisesRegex(RuntimeError, "verified serving generation|retained asset favicon.svg"):
                        switch()
                    self.assertEqual(original, env.read_text())
                    self.assertEqual([], list((root / "snapshots").glob("*")))
                    self.assertNotIn("api", calls)
                    if rejected == "generation":
                        self.assertEqual([], calls)
                else:
                    switch()
                    snapshot = root / remote.env_read(env)[remote.WEB_ASSET_PATH]
                    self.assertEqual(["api", "frontend"], calls[-2:])
                    self.assertEqual({"chunk-b.js", "chunk-c.js", "chunk-d.js", "favicon.svg"},
                                     {path.name for path in snapshot.iterdir()})
                    self.assertEqual("original", (snapshot / "favicon.svg").read_text())
                    for manifest in (snapshot.parent / "releases").glob("*.json"):
                        self.assertIn("favicon.svg", json.loads(manifest.read_text())["files"])
                    self.assertEqual([snapshot.parent], list((root / "snapshots").iterdir()))
            self.assertEqual({"chunk-a.js", "chunk-b.js", "chunk-c.js", "favicon.svg", "stray.js"},
                             {path.name for path in live.iterdir()})
            self.assertEqual("original", (live / "favicon.svg").read_text())

    def test_failure_streak_is_measured_through_the_recovering_probe(self):
        sampler = deploy.AvailabilitySampler(["probe"], 1)
        results = iter([1, 0])
        clock = iter([10.0, 10.0, 13.5, 14.0])
        with patch.object(deploy.subprocess, "run", side_effect=lambda *a, **k: subprocess.CompletedProcess(a, next(results))), \
                patch.object(deploy.time, "monotonic", side_effect=lambda: next(clock)):
            sampler.sample()
            sampler.sample()
        self.assertEqual(4.0, sampler.longest)

    def test_edge_hold_outlasts_the_bounded_api_replacement(self):
        stack = ROOT.parent / "compose" / "monolith-networked"
        for mode in ("public", "private", "cloudflare"):
            caddy = (stack / f"Caddyfile.{mode}").read_text()
            holds = {int(v) for v in __import__("re").findall(r"lb_try_duration (\d+)s", caddy)}
            self.assertEqual({remote.EDGE_HOLD_SECONDS}, holds)
        self.assertLess(remote.API_STOP_SECONDS + remote.API_WAIT_SECONDS, remote.API_SWITCH_SECONDS)
        self.assertLess(remote.API_SWITCH_SECONDS, remote.EDGE_HOLD_SECONDS)
        self.assertLess(remote.EDGE_HOLD_SECONDS, 100)

    def test_retained_web_assets_refuse_links_and_unidentified_releases(self):
        with tempfile.TemporaryDirectory() as folder:
            staged = Path(folder) / "stage"
            staged.mkdir()
            with self.assertRaisesRegex(RuntimeError, "hex image identity"):
                retain_fixture(Path(folder) / "out", staged, "../escape")
            (staged / "link.js").symlink_to("/etc/passwd")
            with self.assertRaisesRegex(RuntimeError, "symbolic link"):
                retain_fixture(Path(folder) / "out", staged, "a" * 12)

    def test_server_switch_and_rollback_restore_snapshot_fields(self):
        digest = "b" * 64
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            env = root / "server.env"
            engine = root / "engine.env"
            # The installed stack predates the new digest and gate variables.
            env.write_text(f"STUDIO_DATA_DIR={root}\nLEGACY_SETTING=1\n")
            engine.write_text("ORCHESTRATOR_ENGINE_IMAGE_REF=repo/engine@sha256:" + "a" * 64 + "\n")
            host = {"role": "server", "envFile": str(env), "engineEnvFile": str(engine),
                    "composeDir": str(root), "engineComposeDir": str(root), "healthUrl": "http://fake/health",
                    "gateSshHost": "new-gate", "composeProject": "agent-studio-website"}
            settings = {"artifactRegistry": "registry.example",
                        "images": {"api": "registry.example/api", "web": "registry.example/web"}}
            request = {"host": host, "settings": settings, "fields": [], "action": "snapshot"}
            old = {"api": remote.LEGACY_GHCR_REPOSITORIES["api"] + ":old-tag",
                   "frontend": remote.LEGACY_GHCR_REPOSITORIES["web"] + ":old-tag"}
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
                    repository = remote.LEGACY_GHCR_REPOSITORIES[
                        "api" if argv[-1] in (ids["api"], old["api"]) else "web"]
                    return json.dumps([repository + "@sha256:" + "a" * 64])
                if "org.opencontainers.image.revision" in argv[-2]:
                    return "a" * 40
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
            running_env = ("RemoteGate__SshHost=kori-gate\nRemoteGate__WorkerPath=/old/worker\n"
                           "RuntimeCompatibility__SshReleases__kori-gate__Release=old-gate\n"
                           "RuntimeCompatibility__SshReleases__kori-gate__Revision=" + "a" * 40)
            with patch.object(remote, "run", side_effect=snapshot_run):
                recorded = remote.main(request)["value"]
            self.assertEqual(("old-gate", "a" * 40), (recorded["gateRelease"], recorded["gateRevision"]))
            self.assertEqual(before["apiImage"], old["api"])
            self.assertEqual(before["apiDigest"], "a" * 64)
            self.assertEqual(before["apiImageId"], ids["api"])
            def fake_run(argv, cwd=None, timeout=None):
                if argv[1:3] == ["compose", "--env-file"] and argv[4] == "config":
                    return rendered_stack(argv[3])
                if argv[:3] == ["docker", "image", "inspect"]:
                    if "org.opencontainers.image.revision" in argv[-2]:
                        return "b" * 40
                    return ids["api" if "registry.example/api" in argv[-1] else "frontend"]
                if argv[:2] == ["docker", "inspect"] and ".Image" in argv[-2]:
                    return ids[argv[-1]]
                if "{{.State.Health.Status}}" in argv:
                    return "healthy"
                return ""
            fence = {"owner": "deploy-64", "deadlineUtc": 150, "expiresUtc": 300, "gateRelease": "e" * 64,
                     "commit": "b" * 40, "previous": before, "workerPath": "/new/worker",
                     "apiImage": f"registry.example/api@sha256:{digest}", "webImage": f"registry.example/web@sha256:{digest}"}
            with patch.object(remote, "run", side_effect=fake_run) as commands, \
                 patch.object(remote, "server_snapshot", return_value=before), \
                 patch.object(remote.time, "time", return_value=100) as clock, \
                 patch.object(remote, "verify_edge_proxy"), \
                 patch.object(remote, "stage_switch_web_assets", side_effect=make_snapshot) as stage, \
                 patch.object(remote, "compose_ps", side_effect=lambda _dir, _env, service, **_: service):
                request.update(action="server_switch", fields=[fence["apiImage"], fence["webImage"],
                                                               fence["workerPath"], json.dumps(fence)])
                self.assertTrue(remote.main(request)["switched"])
                self.assertEqual(remote.env_read(env)["STUDIO_GATE_WORKER_PATH"], "/new/worker")
                # AGT-4758: the recorded gate release moves with the worker path.
                self.assertEqual(remote.env_read(env)["STUDIO_GATE_RELEASE"], "e" * 64)
                self.assertEqual(remote.env_read(env)["STUDIO_GATE_REVISION"], "b" * 40)
                self.assertTrue((root / remote.CATALOG_DIRECTORY).is_dir())
                request.update(action="rollback_server", fields=[json.dumps(before), json.dumps(fence)])
                with self.assertRaisesRegex(RuntimeError, "approved window"):
                    remote.main(request)
                clock.return_value = 150
                remote.env_set(env, {remote.SERVER_OWNER: "newer-switch"})
                self.assertEqual(remote.main(request), {"owned": False, "restored": False})
                self.assertEqual(remote.env_read(env)[remote.SERVER_OWNER], "newer-switch")
                remote.env_set(env, {remote.SERVER_OWNER: fence["owner"]})
                self.assertTrue(remote.main(request)["restored"])
                self.assertTrue(remote.main(request)["restored"])
            self.assertFalse(any("pull" in call.args[0] and "never" not in call.args[0]
                                 for call in commands.call_args_list))
            self.assertEqual([f"registry.example/web@sha256:{digest}", "registry.example/web@sha256:" + "a" * 64],
                             [call.args[4] for call in stage.call_args_list])
            self.assertEqual(remote.env_read(env)["STUDIO_API_DIGEST"], "a" * 64)
            self.assertNotIn("STUDIO_GATE_SSH_HOST", remote.env_read(env))
            self.assertNotIn("STUDIO_GATE_WORKER_PATH", remote.env_read(env))
            self.assertNotIn("STUDIO_GATE_RELEASE", remote.env_read(env))
            self.assertNotIn("STUDIO_GATE_REVISION", remote.env_read(env))

    def test_confirmed_candidate_lease_refuses_a_newer_switch(self):
        with tempfile.TemporaryDirectory() as folder:
            env = Path(folder) / "server.env"
            env.touch()
            remote.lease_path(env).write_text(json.dumps({"owner": "deploy-64", "untilUtc": 300}))
            with patch.object(remote.time, "time", return_value=200):
                remote.require_no_foreign_lease(env, "deploy-64")
                with self.assertRaisesRegex(RuntimeError, "still holds the server"):
                    remote.require_no_foreign_lease(env, "deploy-65")
            with patch.object(remote.time, "time", return_value=300):
                remote.require_no_foreign_lease(env, "deploy-65")

    def test_interrupted_rollback_retry_reactivates_captured_release(self):
        with tempfile.TemporaryDirectory() as folder:
            env = Path(folder) / "server.env"
            previous = {"apiDigest": "a" * 64, "webDigest": "b" * 64, "apiImageId": "sha256:" + "c" * 64,
                        "webImageId": "sha256:" + "d" * 64, "gateSshHost": "gate", "workerPath": "/old"}
            fence = {"owner": "deploy-64", "deadlineUtc": 150, "expiresUtc": 300, "previous": previous}
            env.touch()
            remote.env_set(env, {"STUDIO_API_DIGEST": "a" * 64, "STUDIO_WEB_DIGEST": "b" * 64,
                                 "STUDIO_API_IMAGE_REPOSITORY": "registry.example/api",
                                 "STUDIO_WEB_IMAGE_REPOSITORY": "registry.example/web",
                                 "STUDIO_GATE_SSH_HOST": "gate", "STUDIO_GATE_WORKER_PATH": "/old",
                                 remote.SERVER_OWNER: "rollback:deploy-64"})
            host = {"envFile": str(env), "composeDir": folder, "healthUrl": "http://fake/health"}
            config = {"artifactRegistry": "registry.example",
                      "images": {"api": "registry.example/api", "web": "registry.example/web"}}
            ids = {"api": "c" * 64, "web": "d" * 64}
            activated = []
            with patch.object(remote, "run", side_effect=lambda argv, cwd=None: "") , \
                 patch.object(remote, "image_identity", side_effect=lambda ref: ids["api" if "api" in ref else "web"]), \
                 patch.object(remote.time, "time", return_value=200), \
                 patch.object(remote, "compose_ps", side_effect=RuntimeError("api is down")), \
                 patch.object(remote, "switch_server_locked",
                              side_effect=lambda *args: activated.append(args[5](args[4]))):
                with self.assertRaisesRegex(RuntimeError, "api is down"):
                    remote.restore_server(host, config, fence)
            self.assertEqual(1, len(activated))

    def test_healthy_generic_probe_cannot_confirm_old_or_unready_candidate(self):
        with tempfile.TemporaryDirectory() as folder:
            env = Path(folder) / "server.env"
            env.touch()
            host = {"envFile": str(env), "healthUrl": "http://fake/health",
                    "composeProject": "studio", "gateSshHost": "gate"}
            fence = {"owner": "deploy-64", "commit": "b" * 40, "workerPath": "/worker", "expiresUtc": 300,
                     "apiImage": "repo/api@sha256:" + "a" * 64, "webImage": "repo/web@sha256:" + "c" * 64}
            remote.env_set(env, remote.candidate_settings(host, fence))
            health = "starting"
            revision = fence["commit"]

            def observe(argv):
                if argv[0] == "curl":
                    return "ok"
                if remote.IMAGE_REVISION in argv:
                    return revision
                if "{{.State.Health.Status}}" in argv:
                    return health
                if "{{.Image}}" in argv:
                    return "sha256:" + "d" * 64
                raise AssertionError(argv)

            with patch.object(remote, "run", side_effect=observe), \
                 patch.object(remote, "running_compose_service", side_effect=lambda _, service: service), \
                 patch.object(remote, "image_identity", return_value="d" * 64):
                self.assertFalse(remote.observe_candidate(host, fence)["healthy"])
                health = "healthy"
                revision = "a" * 40
                self.assertFalse(remote.observe_candidate(host, fence)["matched"])
                revision = fence["commit"]
                self.assertTrue(remote.observe_candidate(host, fence)["matched"])
            self.assertEqual({"owner": "deploy-64", "untilUtc": 300},
                             json.loads(remote.lease_path(env).read_text()))

    def test_engine_switch_and_rollback_restore_previous_image(self):
        with tempfile.TemporaryDirectory() as folder:
            env = Path(folder) / "engine.env"
            repository = "registry.example/engine"
            legacy = remote.LEGACY_GHCR_REPOSITORIES["engine"] + "@sha256:" + "a" * 64
            old = repository + "@sha256:" + "a" * 64
            new = repository + "@sha256:" + "b" * 64
            commit = "b" * 40
            env.write_text("ORCHESTRATOR_ENGINE_IMAGE_REF=" + old + "\n")
            host = {"role": "engine", "engineEnvFile": str(env), "engineComposeDir": folder,
                    "engineComposeProject": "agent-studio-monolith-engine"}
            settings = {"artifactRegistry": "registry.example", "images": {"engine": repository}}
            request = {"action": "snapshot", "host": host, "settings": settings, "fields": []}
            with patch.object(remote, "run", side_effect=["engine-container", legacy, "sha256:" + "a" * 64]):
                previous = remote.main(request)["value"]
            self.assertEqual(legacy, previous["engineVersion"])

            def docker(argv, cwd=None, timeout=None):
                if argv[1:3] == ["compose", "--env-file"] and argv[4] == "config":
                    image = remote.env_read(argv[3])["ORCHESTRATOR_ENGINE_IMAGE_REF"]
                    return json.dumps({"services": {"orchestrator-engine": {"image": image}}})
                if argv[-2] == remote.IMAGE_REVISION:
                    return commit
                if "{{.State.Health.Status}}" in argv:
                    return "healthy"
                if "{{.Config.Image}}" in argv:
                    return old
                return "sha256:" + "a" * 64

            with patch.object(remote, "run", side_effect=docker), \
                 patch.object(remote, "compose_ps", return_value="engine-container"):
                request.update(action="engine_switch", fields=[new, commit])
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
            root = Path(folder)
            env = root / "review.env"
            env.write_text("REVIEW_IMAGE_REF=old\n")
            (root / ("a" * 64)).mkdir()
            repository = "registry.example/review"
            host = {"role": "review", "reviewDrainCommand": ["fake-drain"],
                    "reviewIdleCommand": ["fake-idle"], "reviewEnvFile": str(env),
                    "runnerReleaseRoot": folder, "reviewImageRepository": repository}
            request = {"action": "review_recreate", "host": host, "settings": {"artifactRegistry": "registry.example"},
                       "fields": [repository + "@sha256:" + "b" * 64, "plan", "a" * 64,
                                  json.dumps({"image": repository + "@sha256:" + "c" * 64})]}
            with patch.object(remote, "run", side_effect=["plan", "", '{"idle":false}']):
                with self.assertRaisesRegex(RuntimeError, "busy"):
                    remote.main(request)
            self.assertEqual(remote.env_read(env)["REVIEW_IMAGE_REF"], "old")

    def test_review_cli_pins_match_server_targets_and_exact_sudo_rule(self):
        repository = ROOT.parents[1]
        targets = json.loads((repository / "task-server/appsettings.json").read_text())["TaskServer"]
        codex, claude = targets["CodexCliTargetVersion"], targets["ClaudeCliTargetVersion"]
        agy_dir = repository / "deploy/agy"
        recipe = remote.review_dockerfile("old-base@sha256:" + "a" * 64, "b" * 40, "plan", "release", "now",
                                          (agy_dir / "agy-release.json").read_text(),
                                          (agy_dir / "install-image-cli.sh").read_text())
        self.assertIn(f"@openai/codex@{codex}", recipe)
        self.assertIn(f"@anthropic-ai/claude-code@{claude}", recipe)
        sudoers = (repository / "deploy/agent-host/sudoers.d/agent-runner").read_text()
        self.assertIn(f"update-clis {codex} {claude}", sudoers)

    def test_review_build_stamps_the_release_identity_into_the_image(self):
        commit = "3d61e8b0c4ab" + "0" * 28
        base = "registry.example/review-base@sha256:" + "c" * 64
        repository = ROOT.parents[1]
        agy_dir = repository / "deploy/agy"
        pin = json.loads((agy_dir / "agy-release.json").read_text())
        installer = (agy_dir / "install-image-cli.sh").read_text()
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            release = root / "release"
            release.mkdir()
            (release / "agent-host").write_text("binary")
            archive = root / "runner.tar.gz"
            with tarfile.open(archive, "w:gz") as bundle:
                bundle.add(release / "agent-host", "agent-host")
            agent_sha = remote.digest(archive)
            host = {"id": "review", "role": "review", "reviewBaseImage": base,
                    "reviewImageRepository": "registry.example/review"}
            config = {"repository": str(repository), "artifactRegistry": "registry.example", "artifactBuilder": {
                "address": "tcp://builder.example:1234", "ca": "/fixture/ca",
                "certificate": "/fixture/cert", "key": "/fixture/key"}}
            seen = {}

            def fake_run(argv, cwd=None, env=None):
                if argv[0] == "git":
                    self.assertEqual(["git", "--no-replace-objects", "-C", str(repository), "show"], argv[:-1])
                    self.assertEqual(commit, argv[-1].split(":")[0])
                    return {
                        f"{commit}:deploy/agy/agy-release.json": json.dumps(pin),
                        f"{commit}:deploy/agy/install-image-cli.sh": installer,
                    }[argv[-1]]
                self.assertEqual("buildctl", argv[0])
                self.assertIn("tcp://builder.example:1234", argv)
                self.assertEqual("/fixture/cert", argv[argv.index("--tlscert") + 1])
                self.assertEqual({"auths": {"https://index.docker.io/v1/": {}}},
                                 json.loads((Path(env["DOCKER_CONFIG"]) / "config.json").read_text()))
                self.assertTrue(any(value.startswith("type=image,name=registry.example/review:") for value in argv))
                seen["dockerfile"] = (Path(cwd) / "Dockerfile").read_text()
                self.assertEqual("binary", (Path(cwd) / "publish/agent-host").read_text())
                Path(argv[argv.index("--metadata-file") + 1]).write_text(
                    json.dumps({"containerimage.digest": "sha256:" + "d" * 64}))
                return ""

            args = (config, host, commit, agent_sha, "2026-11-09T10:12:03.456789Z", archive)
            with patch.object(adapter, "run", fake_run):
                result = adapter.build_review(*args)
                dockerfile = seen["dockerfile"]
                self.assertEqual(result["planDigest"], adapter.build_review(*args)["planDigest"])
                with patch.object(remote, "CODEX_CLI_VERSION", "0.166.0"):
                    self.assertNotEqual(result["planDigest"], adapter.build_review(*args)["planDigest"])
                with patch.dict(pin["linux_amd64"], {"sha512": "0" * 128}):
                    self.assertNotEqual(result["planDigest"], adapter.build_review(*args)["planDigest"])
        self.assertEqual(result["releaseId"], "20261109T101203Z-review-3d61e8b0c4ab")
        self.assertEqual(result["builtAt"], "2026-11-09T10:12:03Z")
        self.assertIn("RUNNER_RELEASE_ID=20261109T101203Z-review-3d61e8b0c4ab", dockerfile)
        self.assertIn(f"RUNNER_RELEASE_COMMIT={commit}", dockerfile)
        self.assertIn("RUNNER_RELEASE_BUILT_AT=2026-11-09T10:12:03Z", dockerfile)
        self.assertIn(f"org.agent-studio.review-plan={result['planDigest']}", dockerfile)
        self.assertIn("npm install --global @openai/codex@0.177.4 @anthropic-ai/claude-code@2.1.354", dockerfile)
        self.assertIn(f"ARG AGY_CLI_VERSION={pin['version']}\n", dockerfile)
        self.assertIn("ENV AGY_CLI_DISABLE_AUTO_UPDATE=true\n", dockerfile)
        self.assertIn(f"\n{json.dumps(pin)}\nAGY_RELEASE_PIN\n", dockerfile)
        self.assertIn(f"\n{installer.rstrip()}\nAGY_INSTALLER\n", dockerfile)
        self.assertIn("RUN sh /tmp/agy-install/install-image-cli.sh /tmp/agy-install/agy-release.json /usr/local/bin",
                      dockerfile)
        self.assertIn("USER root\nRUN npm install", dockerfile)
        self.assertIn("USER agent\nCOPY", dockerfile)



    def test_review_prepare_replaces_and_rolls_back_without_registry_login(self):
        repository = "registry.example/studio/review"
        legacy = "ghcr.io/team/review"
        previous = {"image": legacy + "@sha256:" + "a" * 64}
        old_image = repository + "@sha256:" + "a" * 64
        image = repository + "@sha256:" + "b" * 64
        commit, plan, agent_sha = "b" * 40, "c" * 64, "d" * 64
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            env = root / "review.env"
            env.write_text("REVIEW_IMAGE_REF=" + previous["image"] + "\n")
            releases = root / "releases"
            old_release = releases / "old"
            old_release.mkdir(parents=True)
            (releases / agent_sha).mkdir()
            previous["agentHostRelease"] = str(old_release)
            current = root / "current"
            current.symlink_to(old_release)
            host = {"role": "review", "reviewImageRepository": repository, "legacyReviewImageRepository": legacy,
                    "reviewEnvFile": str(env), "reviewComposeDir": folder, "runnerReleaseRoot": str(releases),
                    "runnerCurrent": str(current), "reviewServices": ["review"], "reviewDrainCommand": ["drain"],
                    "reviewIdleCommand": ["idle"]}
            prepared, pulls = set(), []
            unavailable = False
            active = previous["image"]
            config = {"artifactRegistry": "registry.example"}

            def docker(argv, cwd=None, timeout=None):
                nonlocal active
                if argv[0] == "drain":
                    return ""
                if argv[0] == "idle":
                    return '{"idle":true}'
                if argv[1] == "--config":
                    self.assertEqual(["--host", "unix:///var/run/docker.sock", "pull"], argv[3:6])
                    self.assertEqual({"auths": {"https://index.docker.io/v1/": {}}},
                                     json.loads((Path(argv[2]) / "config.json").read_text()))
                    ref = argv[-1]
                    self.assertIn(ref, (image, old_image))
                    pulls.append(ref)
                    if unavailable:
                        raise RuntimeError("mirror offline")
                    prepared.add(ref)
                    return ""
                if argv[2] == "inspect" and argv[1] == "image":
                    if argv[-1] not in prepared:
                        raise RuntimeError("not staged")
                    return {remote.IMAGE_REVISION: commit, remote.REVIEW_PLAN_LABEL: plan,
                            "{{.Id}}": "sha256:" + "f" * 64}[argv[-2]]
                if argv[1] == "compose":
                    rendered = remote.env_read(argv[3])["REVIEW_IMAGE_REF"]
                    if argv[4] == "config":
                        return json.dumps({"services": {"review": {"image": rendered}}})
                    self.assertEqual(["--pull", "never"], argv[-3:-1])
                    self.assertIn(rendered, prepared)
                    active = rendered
                    return ""
                if argv[1] == "inspect":
                    return active if argv[-2] == "{{.Config.Image}}" else "healthy"
                raise AssertionError(argv)

            def invoke(action, *fields):
                return remote.main({"action": action, "host": host, "settings": config, "fields": fields})

            with patch.object(remote, "run", side_effect=docker), patch.object(remote, "compose_ps", return_value="review"):
                spec = json.dumps({"image": image, "commit": commit, "plan": plan, "previous": previous})
                self.assertEqual({"prepared": True}, invoke("prepare_images", spec))
                self.assertEqual([image, old_image], pulls)
                self.assertEqual({"recreated": True}, invoke("review_recreate", image, plan, agent_sha,
                                                             json.dumps(previous)))
                self.assertEqual(image, active)
                self.assertEqual(old_image, remote.env_read(env)["REVIEW_PREVIOUS_IMAGE_REF"])
                self.assertEqual(releases / agent_sha, current.resolve())
                unavailable = True
                self.assertEqual({"restored": True}, invoke("rollback_review", json.dumps(previous)))
                self.assertEqual(old_image, active)
                self.assertEqual(old_release, current.resolve())
                prepared.remove(image)
                with self.assertRaisesRegex(remote.ArtifactDeliveryError, "check registry identity and digest replication"):
                    invoke("prepare_images", spec)
                self.assertEqual(old_image, active)
                self.assertEqual(old_image, remote.env_read(env)["REVIEW_IMAGE_REF"])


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


def release_tar(path, files, prefix=""):
    target = {"fileobj": path} if isinstance(path, io.BytesIO) else {"name": path}
    with tarfile.open(mode="w:gz" if str(path).endswith(".gz") else "w", **target) as archive:
        for name, data in files.items():
            info = tarfile.TarInfo(prefix + name)
            info.size = len(data)
            info.mode = 0o755 if name.endswith("agent-host") else 0o644
            archive.addfile(info, io.BytesIO(data))
    return path


class RuntimeCatalogTests(unittest.TestCase):
    """AGT-4758: the networked deploy writes the runtime compatibility artifact catalog."""

    API = "repo/api@sha256:" + "a" * 64
    REVIEW = "repo/review@sha256:" + "e" * 64

    def setUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.root = Path(self.folder.name)
        (self.root / "data").mkdir()
        self.env = self.root / "server.env"
        self.env.write_text(f"STUDIO_DATA_DIR={self.root / 'data'}\n")
        self.catalog = self.root / "data" / remote.CATALOG_DIRECTORY
        self.host = {"id": "server", "role": "server", "envFile": str(self.env)}

    def tearDown(self):
        self.folder.cleanup()

    def write(self, owner, commit, studio=None):
        runner = release_tar(self.root / f"agent-{owner}.tar.gz",
                             {"agent-host.dll": commit.encode(), "agent-host.deps.json": b"{}",
                              "agent-host": b"apphost"})
        gate = release_tar(self.root / f"gate-{owner}.tar.gz", {"OrchestratorApi.dll": b"gate " + commit.encode()})
        files = studio or {"OrchestratorApi.dll": b"studio " + commit.encode(), "agent-rules/core.md": b"rules"}
        spec = {"owner": owner, "commit": commit, "apiImage": self.API, "readers": [
            {"role": "gate", "release": "gate-" + commit[:12], "archive": "gate_worker"},
            {"role": "runner", "host": "coding", "release": "coding-" + commit[:12], "integrity": None,
             "archive": "agent_host"},
            {"role": "runner", "host": "review", "release": "review-" + commit[:12], "integrity": self.REVIEW,
             "archive": "agent_host"}]}

        def docker(argv, cwd=None, timeout=None):
            if argv[:2] == ["docker", "create"]:
                self.assertEqual(["--pull=never", self.API], argv[2:])
                return "studio-container"
            if argv[:2] == ["docker", "rm"]:
                return ""
            self.assertEqual(["docker", "image", "inspect", "--format", remote.IMAGE_REVISION, self.API], argv)
            return commit

        def copy(argv, stdout, stderr, timeout):
            # docker cp of a directory streams a tar whose entries start with its name.
            self.assertEqual(["docker", "cp", "studio-container:/app", "-"], argv)
            buffer = io.BytesIO()
            release_tar(buffer, files, "app/")
            stdout.write(buffer.getvalue())
            return subprocess.CompletedProcess(argv, 0, None, b"")

        fields = [json.dumps(spec), str(runner), remote.digest(runner), str(gate), remote.digest(gate)]
        with patch.object(remote, "run", side_effect=docker), patch.object(remote.subprocess, "run", side_effect=copy):
            return remote.main({"action": "runtime_catalog", "host": self.host,
                                "settings": {"images": {"api": "repo/api"}}, "fields": fields})

    def records(self):
        return json.loads((self.catalog / "catalog.json").read_text())

    def test_one_record_per_reader_role_names_an_archive_with_its_sha256(self):
        commit = "1" * 40
        result = self.write("a" * 32, commit)

        catalog = self.records()
        self.assertEqual(catalog, result["records"])
        self.assertEqual([("studio", "untagged", None), ("gate", "gate-111111111111", None),
                          ("runner", "coding-111111111111", None), ("runner", "review-111111111111", self.REVIEW)],
                         [(record["role"], record["release"], record["integrity"]) for record in catalog])
        entry_points = {"studio": "OrchestratorApi.dll", "gate": "OrchestratorApi.dll", "runner": "agent-host.dll"}
        for record in catalog:
            self.assertEqual(commit, record["revision"])
            self.assertEqual(entry_points[record["role"]], record["entryPoint"])
            archive = self.catalog / record["archive"]
            self.assertEqual(record["sha256"], remote.digest(archive))
            self.assertEqual(record["archive"], record["sha256"] + ".zip")
            self.assertEqual(0o644, archive.stat().st_mode & 0o777)
            with zipfile.ZipFile(archive) as content:
                self.assertIn(record["entryPoint"], content.namelist())
                self.assertFalse(any(name.startswith("app/") for name in content.namelist()))
        # Coding and review runners of one release share its archive.
        self.assertEqual(catalog[2]["archive"], catalog[3]["archive"])
        self.assertEqual(3, len(list(self.catalog.glob("*.zip"))))
        self.assertEqual(0o644, (self.catalog / "catalog.json").stat().st_mode & 0o777)
        # The same deploy writes identical archives again.
        self.assertEqual(catalog, self.write("a" * 32, commit)["records"])

    def test_studio_record_reports_the_build_manifest_identity(self):
        published = "2" * 40
        manifest = {"schemaVersion": 1, "tag": "v1.2.3", "commit": "1" * 40, "dirty": False,
                    "integrity": "sha256-studio"}
        result = self.write("a" * 32, "1" * 40, {"OrchestratorApi.dll": b"studio",
                                                  "build-manifest.json": json.dumps(manifest).encode(),
                                                  "RELEASE-SHA": (published + "\n").encode()})
        studio = result["records"][0]
        self.assertEqual(("v1.2.3", published, "sha256-studio"),
                         (studio["release"], studio["revision"], studio["integrity"]))

    def test_keeps_hand_records_and_without_a_reader_cohort_prunes_nothing(self):
        # AGT-5032: only a retention with the observed reader cohort retires generations
        # (test_runtime_retention.py). A write without one, like the hand rebuild, only adds.
        self.catalog.mkdir()
        hand = {"role": "runner", "release": "hand", "revision": "f" * 40, "integrity": None,
                "archive": "hand.zip", "sha256": "0" * 64, "entryPoint": "agent-host.dll"}
        (self.catalog / "catalog.json").write_text(json.dumps([hand]))
        first = self.write("a" * 32, "1" * 40)["records"]
        second = self.write("b" * 32, "2" * 40)["records"]
        # A retry of the same deploy keeps its generation instead of adding one.
        self.write("b" * 32, "2" * 40)
        self.assertEqual([hand, *first, *second], self.records())

        third = self.write("c" * 32, "3" * 40)

        self.assertEqual([hand, *first, *second, *third["records"]], self.records())
        self.assertEqual(([], [], None), (third["pruned"], third["removedArchives"], third["retention"]))
        on_disk = {path.name for path in self.catalog.glob("*.zip")}
        self.assertEqual({record["archive"] for record in first + second + third["records"]}, on_disk)
        generations = json.loads((self.catalog / "deploy-generations.json").read_text())
        self.assertEqual(["a" * 32, "b" * 32, "c" * 32], [item["owner"] for item in generations])
        self.assertEqual(["1" * 40, "2" * 40, "3" * 40], [item["commit"] for item in generations])

    def test_an_unreadable_catalog_fails_before_any_change(self):
        self.catalog.mkdir()
        (self.catalog / "catalog.json").write_text("[{")
        with self.assertRaisesRegex(RuntimeError, "rebuild it by hand"):
            self.write("a" * 32, "1" * 40)
        self.assertEqual("[{", (self.catalog / "catalog.json").read_text())
        self.assertEqual([], list(self.catalog.glob("*.zip")))

    def test_a_reader_without_a_known_release_fails_and_names_its_role(self):
        manifest = {"hosts": [{"id": "server", "role": "server"}, {"id": "coding", "role": "coding"},
                              {"id": "review", "role": "review"}]}
        state = {"id": "a" * 32, "commit": "1" * 40, "artifacts": {"api": {"ref": self.API}},
                 "gateRelease": "gate", "runnerReleases": {"coding": {"release": "coding", "integrity": None}}}
        with self.assertRaisesRegex(deploy.DeployError, "no runner release on review"):
            deploy.runtime_catalog_spec(manifest, state)
        state["runnerReleases"]["review"] = {"release": "review", "integrity": self.REVIEW}
        del state["gateRelease"]
        with self.assertRaisesRegex(deploy.DeployError, "no gate release"):
            deploy.runtime_catalog_spec(manifest, state)
        state["gateRelease"] = "gate"
        self.assertEqual(["gate", "coding", "review"],
                         [reader["release"] for reader in deploy.runtime_catalog_spec(manifest, state)["readers"]])


if __name__ == "__main__":
    unittest.main()
