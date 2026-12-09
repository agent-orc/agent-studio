#!/usr/bin/env python3
"""Release publication must remain downstream of every install smoke."""

from pathlib import Path
import re
import unittest


WORKFLOW = Path(__file__).resolve().parents[2] / ".github/workflows/release.yml"


class ReleaseWorkflowTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.source = WORKFLOW.read_text()
        cls.jobs = {}
        for match in re.finditer(r"(?m)^  ([a-z][a-z-]+):\n", cls.source):
            end = re.search(r"(?m)^  [a-z][a-z-]+:\n", cls.source[match.end():])
            cls.jobs[match.group(1)] = cls.source[match.end():match.end() + end.start()] if end else cls.source[match.end():]

    def dependencies(self, job):
        match = re.search(r"(?m)^    needs: (.+)$", self.jobs[job])
        if not match:
            return set()
        return set(re.findall(r"[a-z][a-z-]+", match.group(1)))

    def ancestors(self, job):
        found = set()
        pending = list(self.dependencies(job))
        while pending:
            dependency = pending.pop()
            if dependency in found:
                continue
            found.add(dependency)
            pending.extend(self.dependencies(dependency))
        return found

    def test_release_workflow_pins_every_remote_action_to_a_commit(self):
        for action in re.findall(r"(?m)^\s*(?:- )?uses: (\S+)", self.source):
            if action.startswith("./"):
                continue
            with self.subTest(action=action):
                self.assertRegex(action, r"@[a-f0-9]{40}$")

    def test_publication_depends_on_every_install_smoke(self):
        smokes = {
            "install-smoke-linux",
            "install-smoke-windows",
            "install-native-linux-containers",
        }
        for publisher in ("publish-images", "publish-release", "promote-images"):
            with self.subTest(publisher=publisher):
                self.assertTrue(smokes <= self.ancestors(publisher))
                self.assertIn("if: github.event_name == 'push'", self.jobs[publisher])

    def test_signed_tag_and_security_posture_precede_release_publication(self):
        for publisher in ("publish-images", "publish-release", "promote-images"):
            self.assertTrue({"security-posture", "version"} <= self.ancestors(publisher))
        self.assertIn('verify-tag "$GITHUB_REF"', self.jobs["version"])
        security_workflow = WORKFLOW.with_name("security-posture.yml").read_text()
        self.assertIn("workflow_call:", security_workflow)
        self.assertIn("schedule:", security_workflow)
        self.assertIn("RoutePermissionInventoryTests.Every_route_declares_a_known_permission", security_workflow)
        self.assertIn("security-posture-${{ github.sha }}", security_workflow)

    def test_candidate_is_downloadable_before_publication(self):
        self.assertIn("test-build-release", self.dependencies("build-images"))
        self.assertIn("build-images", self.dependencies("install-smoke-linux"))
        self.assertIn("release-candidate", self.dependencies("publish-images"))
        self.assertIn("name: release-candidate-${{ github.sha }}", self.jobs["release-candidate"])
        self.assertIn("workflow_dispatch", self.source)

    def test_tools_contract_blocks_release_build_and_uploads_receipt(self):
        release_job = self.jobs["test-build-release"]
        tools_step = release_job.split("- name: Tools contract (studio-op)\n", 1)[1].split("- name:", 1)[0]
        self.assertIn("run: node tools/studio-op/tools-contract.mjs", tools_step)
        self.assertNotIn("continue-on-error", tools_step)
        self.assertNotIn("\n        if:", tools_step)
        self.assertLess(release_job.index(tools_step), release_job.index("- name: Build .NET solution"))
        self.assertIn("path: artifacts/tools-contract/tools-contract.json", release_job)
        self.assertIn("test-build-release", self.ancestors("publish-release"))

    def test_staged_images_are_promoted_with_rollback_before_release_creation(self):
        self.assertIn("publish-images", self.dependencies("promote-images"))
        self.assertIn("promote-images", self.dependencies("publish-release"))
        staging = self.jobs["publish-images"]
        promotion = self.jobs["promote-images"]
        self.assertIn('docker push "$image:sha-$short_sha"', staging)
        self.assertNotIn('docker push "$image:v$VERSION"', staging)
        self.assertNotIn('docker push "$image:latest"', staging)
        self.assertIn('scripts/release/promote-images.sh "$VERSION" "$SHA"', promotion)
        self.assertIn('regctl-installer', promotion)

    def test_anonymous_pull_is_nonblocking_post_release_verification(self):
        check = self.jobs["verify-visibility"]
        self.assertIn("publish-release", self.dependencies("verify-visibility"))
        self.assertIn("for asset in install.sh agent-studio-setup SHA256SUMS", check)
        self.assertIn("curl -q --fail --silent --show-error --location", check)
        self.assertIn('[[ "$status" == 200 ]]', check)
        self.assertIn("continue-on-error: true", check)
        self.assertIn('docker --config "$docker_config" buildx imagetools inspect', check)
        self.assertIn("GITHUB_STEP_SUMMARY", check)


if __name__ == "__main__":
    unittest.main()
