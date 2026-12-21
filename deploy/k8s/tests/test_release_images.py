#!/usr/bin/env python3
"""Release image record of the k8s package: record, check and environment (AGT-5030)."""

import json
import os
from pathlib import Path
import stat
import subprocess
import sys
import tempfile
import unittest

PACKAGE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(PACKAGE))

import release_images  # noqa: E402

COMMIT = "".join("0123456789abcdef"[index % 16] for index in range(40))


def digest(character):
    return "sha256:" + character * 64


def released_record(release="v1.2.3"):
    return {
        "schemaVersion": 1,
        "release": release,
        "commit": COMMIT,
        "images": {key: {"repository": repository, "digest": digest("abcde"[index])}
                   for index, (key, (repository, _)) in enumerate(release_images.IMAGES.items())},
    }


class ReleaseImageRecordTests(unittest.TestCase):
    def setUp(self):
        self.scratch = Path(tempfile.mkdtemp(prefix="release-images-"))
        self.addCleanup(lambda: subprocess.run(["rm", "-rf", "--", str(self.scratch)], check=True))

    def run_tool(self, *args, regctl=None):
        environment = dict(os.environ)
        if regctl is not None:
            environment["REGCTL"] = str(regctl)
        return subprocess.run([sys.executable, "-I", str(PACKAGE / "release_images.py"), *args],
                              capture_output=True, text=True, env=environment)

    def fake_regctl(self, digests, failing=None):
        """A regctl that answers `image digest <repository>:<tag>` from a table."""
        script = self.scratch / "regctl"
        table = self.scratch / "digests.json"
        table.write_text(json.dumps(digests))
        script.write_text(
            "#!/usr/bin/env python3\n"
            "import json, sys\n"
            f"table = json.load(open({str(table)!r}))\n"
            f"failing = {failing!r}\n"
            "assert sys.argv[1:3] == ['image', 'digest'], sys.argv\n"
            "if sys.argv[3] == failing:\n"
            "    sys.exit('manifest unknown')\n"
            "print(table[sys.argv[3]])\n")
        script.chmod(script.stat().st_mode | stat.S_IXUSR)
        return script

    def test_checked_in_record_is_the_unreleased_record(self):
        record = release_images.load(PACKAGE / "release-images.json")
        self.assertEqual("unreleased", record["release"])
        self.assertEqual({release_images.UNRELEASED_DIGEST},
                         {entry["digest"] for entry in record["images"].values()})
        with self.assertRaisesRegex(release_images.RecordError, "no release digests"):
            release_images.load(PACKAGE / "release-images.json", released=True)

    def test_record_resolves_every_image_by_its_release_tag(self):
        digests = {f"{repository}:v1.2.3": digest("0123456789"[index + 1])
                   for index, (repository, _) in enumerate(release_images.IMAGES.values())}
        output = self.scratch / "deploy/k8s/release-images.json"
        result = self.run_tool("record", "--release", "v1.2.3", "--commit", COMMIT, "--output", str(output),
                               regctl=self.fake_regctl(digests))
        self.assertEqual(0, result.returncode, result.stderr)
        record = json.loads(output.read_text())
        self.assertEqual("v1.2.3", record["release"])
        self.assertEqual(COMMIT, record["commit"])
        for key, (repository, _) in release_images.IMAGES.items():
            self.assertEqual({"repository": repository, "digest": digests[f"{repository}:v1.2.3"]},
                             record["images"][key])
        release_images.load(output, released=True)

    def test_record_writes_nothing_when_one_image_cannot_be_resolved(self):
        repositories = [repository for repository, _ in release_images.IMAGES.values()]
        digests = {f"{repository}:v1.2.3": digest("a") for repository in repositories}
        output = self.scratch / "release-images.json"
        output.write_text("previous\n")
        result = self.run_tool("record", "--release", "v1.2.3", "--commit", COMMIT, "--output", str(output),
                               regctl=self.fake_regctl(digests, failing=f"{repositories[-1]}:v1.2.3"))
        self.assertEqual(1, result.returncode)
        self.assertIn("could not resolve", result.stderr)
        self.assertEqual("previous\n", output.read_text())

    def test_record_refuses_a_tag_answered_with_something_other_than_a_digest(self):
        digests = {f"{repository}:v1.2.3": "v1.2.3" for repository, _ in release_images.IMAGES.values()}
        result = self.run_tool("record", "--release", "v1.2.3", "--commit", COMMIT,
                               "--output", str(self.scratch / "out.json"), regctl=self.fake_regctl(digests))
        self.assertEqual(1, result.returncode)
        self.assertIn("invalid digest", result.stderr)
        self.assertFalse((self.scratch / "out.json").exists())

    def test_record_refuses_an_invalid_release_id_or_commit(self):
        for release, commit in (("1.2.3", COMMIT), ("v1.2.3", COMMIT[:12]), ("latest", COMMIT)):
            with self.subTest(release=release, commit=commit):
                result = self.run_tool("record", "--release", release, "--commit", commit,
                                       "--output", str(self.scratch / "out.json"), regctl="/bin/false")
                self.assertEqual(1, result.returncode)
                self.assertIn("release id", result.stderr)

    def test_validation_refuses_tags_missing_images_and_foreign_repositories(self):
        cases = {
            "tag instead of digest": lambda r: r["images"]["api"].update(digest="v1.2.3"),
            "short digest": lambda r: r["images"]["web"].update(digest="sha256:abc"),
            "missing image": lambda r: r["images"].pop("operations-agent"),
            "extra image": lambda r: r["images"].update(edge={"repository": "caddy", "digest": digest("e")}),
            "foreign repository": lambda r: r["images"]["api"].update(repository="docker.io/other/api"),
            "zero digest in a release": lambda r: r["images"]["api"].update(digest=release_images.UNRELEASED_DIGEST),
            "missing commit": lambda r: r.update(commit=None),
            "unknown field": lambda r: r.update(latest=True),
        }
        for name, change in cases.items():
            with self.subTest(name):
                record = released_record()
                change(record)
                with self.assertRaises(release_images.RecordError):
                    release_images.validate(record)

    def test_dev_candidate_release_id_is_bound_to_commit(self):
        record = released_record("v1.2.3-dev.sha" + COMMIT)
        self.assertEqual(record, release_images.validate(record, released=True))
        record["release"] = "v1.2.3-dev.sha" + "f" * 40
        with self.assertRaises(release_images.RecordError):
            release_images.validate(record, released=True)

    def test_environment_writes_the_release_record_of_one_folder(self):
        source = self.scratch / "release-images.json"
        source.write_text(json.dumps(released_record()))
        output = self.scratch / "environment/clusters/dev/studio/release.env"
        result = self.run_tool("environment", str(source), "--environment", "dev", "--output", str(output))
        self.assertEqual(0, result.returncode, result.stderr)
        values = dict(line.split("=", 1) for line in output.read_text().splitlines() if not line.startswith("#"))
        expected = {"STUDIO_RELEASE": "v1.2.3", "STUDIO_COMMIT": COMMIT}
        expected.update({setting: released_record()["images"][key]["digest"]
                         for key, (_, setting) in release_images.IMAGES.items()})
        self.assertEqual(expected, values)

    def test_environment_refuses_the_unreleased_record(self):
        output = self.scratch / "release.env"
        result = self.run_tool("environment", str(PACKAGE / "release-images.json"),
                               "--environment", "dev", "--output", str(output))
        self.assertEqual(1, result.returncode)
        self.assertFalse(output.exists())

    def test_environment_template_names_every_release_setting(self):
        template = PACKAGE / "flux/environment-repository/clusters"
        for environment in release_images.ENVIRONMENTS:
            with self.subTest(environment=environment):
                lines = (template / environment / "studio/release.env").read_text().splitlines()
                keys = [line.split("=", 1)[0] for line in lines if line and not line.startswith("#")]
                self.assertEqual(["STUDIO_RELEASE", "STUDIO_COMMIT", *(s for _, s in release_images.IMAGES.values())],
                                 keys)
                written = release_images.environment_record(released_record(), environment).splitlines()
                self.assertEqual(keys, [line.split("=", 1)[0] for line in written if not line.startswith("#")])


if __name__ == "__main__":
    unittest.main()
