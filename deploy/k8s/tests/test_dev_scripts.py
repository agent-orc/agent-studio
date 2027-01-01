#!/usr/bin/env python3
"""The DEV install scripts of AGT-5033: publish-images, write-env and check-dev-isolation.

Registry and Docker are fakes named by REGCTL and DOCKER; the environment
repository is a local bare repository; the authorization matrix is the real
one of AGT-5031 (node). Credential files are created at run time in a
temporary folder outside the repository.
"""

import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
import sys
import tempfile
import unittest

TESTS = Path(__file__).resolve().parent
PACKAGE = TESTS.parent
SCRIPTS = PACKAGE / "scripts"
REPOSITORY = PACKAGE.parents[1]
MATRIX = REPOSITORY / "deploy/identities/authorization-matrix.json"
FIXTURE = TESTS / "fixtures/dev-isolation/inventory.json"
sys.path.insert(0, str(PACKAGE))
sys.path.insert(0, str(TESTS))

import release_images  # noqa: E402
from test_k8s_package import by_kind, containers, documents, kustomize, pod_specs  # noqa: E402

COMMIT = "".join("0123456789abcdef"[(index * 7) % 16] for index in range(40))


def released_record(release="v1.2.3"):
    return {
        "schemaVersion": 1,
        "release": release,
        "commit": COMMIT,
        "images": {key: {"repository": repository, "digest": "sha256:" + "abcde"[index] * 64}
                   for index, (key, (repository, _)) in enumerate(release_images.IMAGES.items())},
    }


class ScriptTestCase(unittest.TestCase):
    def setUp(self):
        self.scratch = Path(tempfile.mkdtemp(prefix="dev-scripts-"))
        self.addCleanup(shutil.rmtree, self.scratch, True)
        self.environment = {key: value for key, value in os.environ.items()
                            if key not in ("STUDIO_REGISTRY_TOKEN_FILE", "STUDIO_ENV_REPO_KEY_FILE", "DOCKER", "REGCTL")}
        self.record_file = self.scratch / "release-images.json"
        self.record_file.write_text(json.dumps(released_record()))

    def script(self, name, *args, cwd=None):
        return subprocess.run([sys.executable, str(SCRIPTS / name), *args], capture_output=True, text=True,
                              env=self.environment, cwd=cwd or self.scratch)

    def credential(self, variable, name):
        """An owner-only credential file outside the repository, built at run time."""
        path = self.scratch / "credentials" / name
        path.parent.mkdir(exist_ok=True)
        path.write_text("test-credential-" + os.urandom(8).hex() + "\n")
        path.chmod(stat.S_IRUSR | stat.S_IWUSR)
        self.environment[variable] = str(path)
        return path


class PublishImagesTests(ScriptTestCase):
    def fakes(self, registry=None, local=None):
        """A Docker that pushes local[ref] into the registry table, and a regctl that reads that table."""
        state = self.scratch / "fake"
        state.mkdir()
        (state / "registry.json").write_text(json.dumps(registry or {}))
        (state / "local.json").write_text(json.dumps(local or {}))
        (state / "calls.log").write_text("")
        common = ("#!/usr/bin/env python3\nimport json, sys\n"
                  f"state = {str(state)!r}\n"
                  "registry = json.load(open(state + '/registry.json'))\n"
                  "local = json.load(open(state + '/local.json'))\n"
                  "open(state + '/calls.log', 'a').write(' '.join(sys.argv[1:]) + '\\n')\n")
        docker = state / "docker"
        docker.write_text(common +
                          "if sys.argv[1] == 'login':\n"
                          "    assert sys.stdin.read().startswith('test-credential-')\n"
                          "elif sys.argv[1:3] == ['image', 'inspect']:\n"
                          "    sys.exit(0 if sys.argv[3] in local else 'No such image')\n"
                          "elif sys.argv[1] == 'push':\n"
                          "    registry[sys.argv[2]] = local[sys.argv[2]]\n"
                          "    json.dump(registry, open(state + '/registry.json', 'w'))\n")
        regctl = state / "regctl"
        regctl.write_text(common +
                          "if sys.argv[1:3] == ['tag', 'ls']:\n"
                          "    print('\\n'.join(r.rsplit(':', 1)[1] for r in registry if r.rsplit(':', 1)[0] == sys.argv[3]))\n"
                          "elif sys.argv[1:3] == ['image', 'digest']:\n"
                          "    print(registry[sys.argv[3]])\n")
        for tool in (docker, regctl):
            tool.chmod(0o755)
        self.environment.update(DOCKER=str(docker), REGCTL=str(regctl))
        return state

    def references(self, release="v1.2.3"):
        return {f"{entry['repository']}:{release}": entry["digest"] for entry in released_record()["images"].values()}

    def test_dry_run_lists_every_release_image_and_touches_nothing(self):
        self.environment.update(DOCKER="/bin/false", REGCTL="/bin/false")
        result = self.script("publish-images", "--release", "v1.2.3", "--dry-run")
        self.assertEqual(0, result.returncode, result.stderr)
        for reference, digest in self.references().items():
            self.assertIn(f"{reference} -> {digest}", result.stdout)
        self.assertIn("ghcr.io/agent-orc/agent-host:v1.2.3", result.stdout)

    def test_refuses_the_unreleased_record_and_the_record_of_another_release(self):
        unreleased = self.script("publish-images", "--release", "v1.2.3", "--dry-run",
                                 "--record", str(PACKAGE / "release-images.json"))
        self.assertEqual(1, unreleased.returncode)
        self.assertIn("unreleased record", unreleased.stderr)
        other = self.script("publish-images", "--release", "v1.2.4", "--dry-run")
        self.assertEqual(1, other.returncode)
        self.assertIn("not of v1.2.4", other.stderr)

    def test_pushes_the_missing_tags_and_verifies_every_digest(self):
        references = self.references()
        present = next(iter(references))
        state = self.fakes(registry={present: references[present]}, local=references)
        self.credential("STUDIO_REGISTRY_TOKEN_FILE", "registry-token")
        result = self.script("publish-images", "--release", "v1.2.3")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(references, json.loads((state / "registry.json").read_text()))
        pushes = [line for line in (state / "calls.log").read_text().splitlines() if line.startswith("push ")]
        self.assertEqual(sorted(f"push {reference}" for reference in references if reference != present), sorted(pushes))
        self.assertIn(f"already holds {references[present]}", result.stdout)

    def test_a_moved_release_tag_is_refused_before_any_push(self):
        references = self.references()
        moved = list(references)[-1]
        state = self.fakes(registry={moved: "sha256:" + "f" * 64}, local=references)
        self.credential("STUDIO_REGISTRY_TOKEN_FILE", "registry-token")
        result = self.script("publish-images", "--release", "v1.2.3")
        self.assertEqual(1, result.returncode)
        self.assertIn("a release tag never moves", result.stderr)
        self.assertNotIn("push ", (state / "calls.log").read_text())

    def test_a_pushed_digest_other_than_the_record_fails(self):
        references = self.references()
        rebuilt = dict(references)
        rebuilt[list(references)[0]] = "sha256:" + "9" * 64
        self.fakes(local=rebuilt)
        self.credential("STUDIO_REGISTRY_TOKEN_FILE", "registry-token")
        result = self.script("publish-images", "--release", "v1.2.3")
        self.assertEqual(1, result.returncode)
        self.assertIn("not as the recorded", result.stderr)

    def test_no_registry_call_without_the_release_builder_credential(self):
        state = self.fakes(local=self.references())
        result = self.script("publish-images", "--release", "v1.2.3")
        self.assertEqual(1, result.returncode)
        self.assertIn("STUDIO_REGISTRY_TOKEN_FILE is not set", result.stderr)
        self.assertEqual("", (state / "calls.log").read_text())


class WriteEnvTests(ScriptTestCase):
    def git(self, *args, cwd):
        return subprocess.run(["git", "-c", "user.name=Operator", "-c", "user.email=operator@studio.invalid",
                               "-c", "commit.gpgsign=false", "-c", "init.defaultBranch=main", *args],
                              cwd=cwd, capture_output=True, text=True, check=True).stdout.strip()

    def environment_repository(self, refuse_pushes=False):
        """A bare origin holding the template, and a clone of it."""
        origin = self.scratch / "origin.git"
        self.git("init", "--quiet", "--bare", str(origin), cwd=self.scratch)
        seed = self.scratch / "seed"
        self.git("init", "--quiet", str(seed), cwd=self.scratch)
        shutil.copytree(PACKAGE / "flux/environment-repository", seed, dirs_exist_ok=True)
        self.git("add", ".", cwd=seed)
        self.git("commit", "--quiet", "-m", "Environment repository from the template", cwd=seed)
        self.git("push", "--quiet", str(origin), "HEAD:main", cwd=seed)
        if refuse_pushes:
            # Stands in for the repository ruleset that refuses a deploy key's push.
            hook = origin / "hooks/pre-receive"
            hook.write_text("#!/bin/sh\necho 'push declined by ruleset' >&2\nexit 1\n")
            hook.chmod(0o755)
        checkout = self.scratch / "checkout"
        self.git("clone", "--quiet", str(origin), str(checkout), cwd=self.scratch)
        return origin, checkout

    def rendered_images(self, folder):
        flux = documents(kustomize(folder / "clusters/dev/studio"))
        applied = by_kind(flux, "Kustomization")["studio-dev"]
        return by_kind(flux, "GitRepository")["studio-dev"], {(i["name"], i["digest"]) for i in applied["spec"]["images"]}

    def test_dry_run_writes_a_dev_folder_whose_images_are_exactly_the_release_digests(self):
        output = self.scratch / "out"
        result = self.script("write-env", "--release", "v1.2.3", "--env", "dev", "--dry-run", "--output", str(output))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(str(output / "clusters/dev"), result.stdout.strip().splitlines()[-1])
        self.assertEqual(release_images.environment_record(released_record(), "dev"),
                         (output / "clusters/dev/studio/release.env").read_text())
        source, images = self.rendered_images(output)
        record = released_record()
        self.assertEqual({(e["repository"], e["digest"]) for e in record["images"].values()}, images)
        self.assertEqual({"commit": COMMIT}, source["spec"]["ref"])
        # What Flux applies: the DEV overlay with exactly these digests, the runner roles included.
        consumer = self.scratch / "consumer"
        consumer.mkdir()
        (consumer / "kustomization.yaml").write_text(json.dumps({
            "apiVersion": "kustomize.config.k8s.io/v1beta1", "kind": "Kustomization",
            "resources": [os.path.relpath(PACKAGE / "overlays/dev", consumer)],
            "images": [{"name": name, "digest": digest} for name, digest in images]}))
        deployed = {c["image"] for _, spec in pod_specs(documents(kustomize(consumer))) for c in containers(spec)}
        self.assertEqual({f"{name}@{digest}" for name, digest in images}, deployed)

    def test_dry_run_copies_the_repository_folder_and_leaves_the_repository_alone(self):
        _, checkout = self.environment_repository()
        before = (checkout / "clusters/dev/studio/release.env").read_text()
        result = self.script("write-env", "--release", "v1.2.3", "--env", "dev", "--dry-run",
                             "--repository", str(checkout))
        self.assertEqual(0, result.returncode, result.stderr)
        written = Path(result.stdout.strip().splitlines()[-1])
        self.addCleanup(shutil.rmtree, written.parents[1], True)
        self.assertEqual(before, (checkout / "clusters/dev/studio/release.env").read_text())
        self.assertEqual("", self.git("status", "--porcelain", cwd=checkout))
        self.assertIn("STUDIO_RUNNER_DIGEST=sha256:" + "e" * 64, (written / "studio/release.env").read_text())
        self.assertFalse((written / ".git").exists())

    def test_prod_is_refused(self):
        result = self.script("write-env", "--release", "v1.2.3", "--env", "prod", "--dry-run")
        self.assertEqual(1, result.returncode)
        self.assertIn("approved promotion", result.stderr)

    def test_deploy_commits_only_the_dev_release_record_as_the_dev_deployer(self):
        origin, checkout = self.environment_repository()
        self.credential("STUDIO_ENV_REPO_KEY_FILE", "env-repo-key")
        result = self.script("write-env", "--release", "v1.2.3", "--env", "dev", "--repository", str(checkout))
        self.assertEqual(0, result.returncode, result.stderr)
        changed = self.git("--git-dir", str(origin), "show", "--name-only", "--format=%an|%s", "main", cwd=self.scratch)
        self.assertEqual(["studio-dev-deployer|Deploy v1.2.3 to dev", "", "clusters/dev/studio/release.env"],
                         changed.splitlines())
        self.assertEqual(release_images.environment_record(released_record(), "dev"),
                         self.git("--git-dir", str(origin), "show", "main:clusters/dev/studio/release.env",
                                  cwd=self.scratch) + "\n")
        again = self.script("write-env", "--release", "v1.2.3", "--env", "dev", "--repository", str(checkout))
        self.assertEqual(0, again.returncode, again.stderr)
        self.assertIn("nothing to deploy", again.stdout)
        self.assertEqual("2", self.git("--git-dir", str(origin), "rev-list", "--count", "main", cwd=self.scratch))

    def test_expected_head_refuses_a_moved_environment(self):
        origin, checkout = self.environment_repository()
        self.credential("STUDIO_ENV_REPO_KEY_FILE", "env-repo-key")
        result = self.script("write-env", "--release", "v1.2.3", "--env", "dev", "--repository", str(checkout),
                             "--expected-head", "f" * 40)
        self.assertEqual(1, result.returncode, result.stderr)
        self.assertIn("head changed", result.stderr)
        self.assertEqual("1", self.git("--git-dir", str(origin), "rev-list", "--count", "main", cwd=self.scratch))

    def test_a_refused_push_undoes_the_deploy_commit(self):
        _, checkout = self.environment_repository(refuse_pushes=True)
        before = self.git("rev-parse", "HEAD", cwd=checkout)
        self.credential("STUDIO_ENV_REPO_KEY_FILE", "env-repo-key")
        result = self.script("write-env", "--release", "v1.2.3", "--env", "dev", "--repository", str(checkout))
        self.assertEqual(1, result.returncode)
        self.assertIn("push was refused", result.stderr)
        self.assertEqual(before, self.git("rev-parse", "HEAD", cwd=checkout))
        self.assertEqual("", self.git("status", "--porcelain", cwd=checkout))

    def test_a_dirty_checkout_or_a_missing_deploy_key_is_refused(self):
        _, checkout = self.environment_repository()
        missing_key = self.script("write-env", "--release", "v1.2.3", "--env", "dev", "--repository", str(checkout))
        self.assertEqual(1, missing_key.returncode)
        self.assertIn("STUDIO_ENV_REPO_KEY_FILE is not set", missing_key.stderr)
        self.credential("STUDIO_ENV_REPO_KEY_FILE", "env-repo-key")
        (checkout / "clusters/dev/kustomization.yaml").write_text("# edited by hand\n")
        dirty = self.script("write-env", "--release", "v1.2.3", "--env", "dev", "--repository", str(checkout))
        self.assertEqual(1, dirty.returncode)
        self.assertIn("uncommitted changes", dirty.stderr)


class CheckDevIsolationTests(ScriptTestCase):
    def check(self, inventory=None, matrix=None):
        inventory_file = self.scratch / "inventory.json"
        inventory_file.write_text(json.dumps(inventory or json.loads(FIXTURE.read_text())))
        args = ["--inventory", str(inventory_file), "--json"]
        if matrix is not None:
            matrix_file = self.scratch / "matrix.json"
            matrix_file.write_text(json.dumps(matrix))
            args += ["--matrix", str(matrix_file)]
        result = self.script("check-dev-isolation", *args)
        report = json.loads(result.stdout)
        failed = {item["check"]: item["problems"] for item in report["checks"] if not item["ok"]}
        return result.returncode, failed

    def inventory(self, change):
        inventory = json.loads(FIXTURE.read_text())
        change(inventory)
        return inventory

    def matrix(self, identity, action, resource):
        matrix = json.loads(MATRIX.read_text())
        next(item for item in matrix["identities"] if item["id"] == identity)["grants"].append(
            {"action": action, "resource": resource})
        return matrix

    def test_the_fixture_installation_passes(self):
        self.assertEqual((0, {}), self.check())

    def test_a_dev_identity_that_can_claim_prod_work_fails(self):
        code, failed = self.check(matrix=self.matrix("dev-coding-runner", "work.claim", "work:prod"))
        self.assertEqual(1, code)
        self.assertTrue(any("dev-coding-runner" in problem for problem in failed["prod-work"]), failed)

    def test_a_dev_runner_credential_accepted_by_prod_fails(self):
        def accepted(inventory):
            inventory["probes"]["devRunnersAtProd"][2]["status"] = 200
        code, failed = self.check(self.inventory(accepted))
        self.assertEqual((1, ["prod-work"]), (code, list(failed)))
        self.assertIn("PROD answered 200 to DEV runner runner_dev_review_a", failed["prod-work"][0])

    def test_a_dev_deploy_identity_that_can_write_clusters_prod_fails(self):
        code, failed = self.check(matrix=self.matrix("studio-dev-deployer", "envrepo.write", "envrepo:clusters/prod"))
        self.assertEqual(1, code)
        self.assertIn("the matrix lets studio-dev-deployer write clusters/prod/", failed["clusters-prod"])

    def test_an_accepted_scratch_push_to_clusters_prod_fails(self):
        code, failed = self.check(self.inventory(lambda i: i["probes"].update(devDeployerPushToProd="accepted")))
        self.assertEqual((1, ["clusters-prod"]), (code, list(failed)))

    def test_shared_state_enrollment_or_identity_fails(self):
        cases = {
            "distinct-state": lambda i: i["dev"]["stateVolumes"][1].update(path="/var/lib/agent-host/dev-runners"),
            "enrollments": lambda i: i["dev"]["runners"][0].update(enrolledAt="https://studio.example.test"),
            "installation-identity": lambda i: i["dev"].update(release={"release": "unreleased", "commit": None}),
        }
        for check, change in cases.items():
            with self.subTest(check):
                self.assertEqual((1, [check]), (lambda r: (r[0], list(r[1])))(self.check(self.inventory(change))))
        shared = self.inventory(lambda i: i["prod"]["runnerIds"].append("runner_dev_coding_b"))
        self.assertIn("enrollments", self.check(shared)[1])
        missing_slot = self.inventory(lambda i: i["dev"]["runners"].pop())
        self.assertIn("enrollments", self.check(missing_slot)[1])
        other_origin = self.inventory(lambda i: i["dev"].update(origin="https://studio-dev.other.internal"))
        self.assertIn("installation-identity", self.check(other_origin)[1])


if __name__ == "__main__":
    unittest.main()
