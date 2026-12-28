"""Compare the warm copy with the normal build, both with the real Angular builder.

Takes about eight minutes, 5 GiB for the copy and as much memory as a normal
build beside it. Needs installed frontend dependencies. Prints the time of three
warm builds and one normal build of this host.
"""
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile
import time
import unittest

ROOT = Path(__file__).resolve().parent.parent
MAIN = "frontend/src/main.ts"
FILE_HASH = re.compile(rb"-[A-Z0-9]{8}(?=\.(?:js|css)\b)")


def files_of(site):
    return {str(path.relative_to(site)): path.read_bytes() for path in site.rglob("*") if path.is_file()}


def without_hash(data):
    return FILE_HASH.sub(b"-HASH", data)


class RealBuildTests(unittest.TestCase):
    def test_warm_and_normal_build_give_the_same_site(self):
        temp = tempfile.TemporaryDirectory(prefix="quick-warm-build-")
        self.addCleanup(temp.cleanup)
        base = Path(temp.name)
        repo = base / "repo"
        env = dict(os.environ, QUICK_WARM_DIR=str(base / "warm"), QUICK_WARM_TIMEOUT="180")

        def run(*command, cwd=repo):
            done = subprocess.run(command, cwd=cwd, env=env, capture_output=True, text=True)
            self.assertEqual(done.returncode, 0, done.stdout[-3000:] + done.stderr[-3000:])
            return done.stdout.strip()

        def timed(label, *command):
            started = time.monotonic()
            run(*command)
            print(f"{label}: {time.monotonic() - started:.1f} s, load {os.getloadavg()[0]:.0f} on {os.cpu_count()} cores", flush=True)

        def commit():
            run("git", "add", "-A")
            run("git", "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-qm", "change")
            return run("git", "rev-parse", "HEAD")

        run("git", "clone", "-q", "--shared", str(ROOT), str(repo), cwd=base)
        live = run("git", "rev-parse", "HEAD")
        (repo / "frontend/src/app/quick-warm-new.ts").write_text("export const quickWarmNew = 'quick-warm-new-file';\n")
        (repo / "frontend/public/quick-warm-new.svg").write_text('<svg xmlns="http://www.w3.org/2000/svg"/>\n')
        main = repo / MAIN
        main.write_text("import { quickWarmNew } from './app/quick-warm-new';\n" + main.read_text()
                        + "\ndocument.documentElement.dataset['quickWarm'] = quickWarmNew;\n")
        quick = commit()

        warm = str(ROOT / "scripts/quick-warm.sh")
        self.addCleanup(lambda: subprocess.run(["bash", warm, "stop"], env=env, check=False, capture_output=True))
        copy = subprocess.Popen(["cp", "-a", str(ROOT / "frontend/node_modules"), str(repo / "frontend/node_modules")])
        timed("start of the copy", "bash", warm, "start", live)
        self.assertEqual(copy.wait(), 0)
        timed("warm build 1, with a new file", "bash", warm, "build", quick, str(base / "quick"))
        timed("warm build 2, live commit", "bash", warm, "build", live, str(base / "live"))
        timed("warm build 3, with a new file", "bash", warm, "build", quick, str(base / "again"))
        timed("normal build", "bash", "scripts/npm-frontend.sh", "run", "build")

        quick_files, live_files = files_of(base / "quick"), files_of(base / "live")
        self.assertEqual(self.comparable(quick_files), self.comparable(files_of(base / "again")))
        self.assertIn("quick-warm-new.svg", quick_files)
        self.assertNotIn("quick-warm-new.svg", live_files)
        self.assertTrue(any(b"quick-warm-new-file" in content for content in quick_files.values()))
        self.assertFalse(any(b"quick-warm-new-file" in content for content in live_files.values()))

        normal_files = files_of(repo / "frontend/dist/frontend/browser")
        warm_site, normal_site = self.comparable(quick_files), self.comparable(normal_files)
        self.assertEqual([name for name, _ in warm_site], [name for name, _ in normal_site])
        different = [(one, other) for one, other in zip(warm_site, normal_site) if one != other]
        print(f"{len(normal_files)} files, {len(different)} with other short names")
        # Difference 3: the commit reaches the running build as text in one source
        # file. The minifier counts the letters of the source to choose its short
        # names, so it can choose others in the one script that holds the commit.
        self.assertLessEqual(len(different), 1)
        for (_, warm_text), (_, normal_text) in different:
            for text in (warm_text, normal_text):
                self.assertIn(quick.encode(), text)
            self.assert_only_short_names(warm_text, normal_text)

    def comparable(self, files):
        """The files without two named differences.

        Difference 1: ngsw.json holds the time of the build.
        Difference 2: the hash in a file name follows from the content, and other
        files name it, so difference 3 changes these hashes too. ngsw.json also
        lists a hash of every file; each one is checked against its file here.
        """
        worker = json.loads(files["ngsw.json"])
        del worker["timestamp"]
        for name, digest in worker.pop("hashTable").items():
            self.assertEqual(hashlib.sha1(files[name.lstrip("/")]).hexdigest(), digest, name)
        for group in worker["assetGroups"]:
            group["urls"] = sorted(without_hash(url.encode()).decode() for url in group["urls"])
        files = {**files, "ngsw.json": json.dumps(worker).encode()}
        return sorted((without_hash(name.encode()), without_hash(content)) for name, content in files.items())

    def assert_only_short_names(self, left, right):
        word = re.compile(rb"[\w$]+")
        self.assertEqual(word.sub(b"_", left), word.sub(b"_", right))
        for one, other in zip(word.findall(left), word.findall(right)):
            if one != other:
                self.assertLessEqual(max(len(one), len(other)), 3, (one, other))


if __name__ == "__main__":
    unittest.main()
