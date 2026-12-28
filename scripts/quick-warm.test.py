"""Run the warm copy and the short check in a small repository with a stand-in builder.

The command, the running build and the short check are the real files. Only the
Angular packages are replaced: "building" copies the source files. A file with
SYNTAX ERROR is an error in the code, CRASH ends the build program, SLOW never
ends. quick-warm-build.test.py uses the real builder.
"""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import time
import unittest

SCRIPTS = Path(__file__).parent
PACKAGES = {
    "@angular-devkit/architect/package.json": '{"exports":{".":"./index.js","./node":"./node.js"}}',
    "@angular-devkit/architect/index.js": """
exports.createBuilder = handler => handler;
exports.Architect = class {
  constructor(host) { this.host = host; }
  async scheduleTarget(target, options, { logger }) {
    const run = (await this.host.loadBuilder())(options, { target, logger });
    let failed;
    (async () => { for await (const _ of run); })().catch(error => failed(error));
    return { output: { subscribe: ({ error }) => { failed = error; } } };
  }
};""",
    "@angular-devkit/architect/node.js": "exports.WorkspaceNodeModulesArchitectHost = class {};",
    "@angular-devkit/core/package.json": '{"exports":{".":"./index.js","./node":"./node.js"}}',
    "@angular-devkit/core/index.js": """
exports.workspaces = { readWorkspace: async () => ({}), createWorkspaceHost: () => ({}) };
exports.schema = { CoreSchemaRegistry: class { addPostTransform() {} }, transforms: {} };
exports.logging = { Logger: class { subscribe(f) { this.info = message => f({ message }); } } };""",
    "@angular-devkit/core/node.js": "exports.NodeJsSyncHost = class {};",
    "@angular/build/package.json": '{"exports":{"./package.json":"./package.json","./private":"./private.js"}}',
    "@angular/build/src/tools/esbuild/watcher.js": """
exports.ChangedFiles = class { modified = new Set(); removed = new Set(); };
exports.createWatcher = () => { throw new Error('The running build must bring its own watcher.'); };""",
    "@angular/build/private.js": """
const fs = require('node:fs'), path = require('node:path');
exports.buildApplicationInternal = async function* (options, { target, logger }) {
  const root = target.project === 'frontend' ? 'src' : 'projects/studio-ui-catalogue/src';
  const seen = new Map();
  const read = file => { seen.set(file, fs.readFileSync(file, 'utf8')); };
  for (const name of fs.readdirSync(root, { recursive: true }))
    if (fs.statSync(path.join(root, name)).isFile()) read(path.resolve(root, name));
  const result = () => {
    const files = {};
    for (const [file, contents] of seen) files[path.relative(root, file)] = { type: 0, origin: 'memory', contents };
    files['licences.txt'] = { type: 4, origin: 'memory', contents: '' };
    const wrong = [...seen.values()].some(text => text.includes('SYNTAX ERROR'));
    if (wrong) logger.info('main.ts: this is wrong');
    return { kind: wrong ? 0 : 1, files };
  };
  const watcher = require('./src/tools/esbuild/watcher.js').createWatcher();
  yield result();
  for await (const { modified, removed } of watcher) {
    // Only the named files are read again, as the real builder does.
    for (const file of modified) if (file.startsWith(path.resolve(root))) read(file);
    for (const file of removed) seen.delete(file);
    const text = [...seen.values()].join('');
    if (text.includes('quickWarmFirstChange')) while (!fs.existsSync(process.env.FIRST_CHANGE)) await new Promise(r => setTimeout(r, 50));
    if (text.includes('CRASH')) throw new Error('The compiler crashed.');
    if (text.includes('SLOW')) await new Promise(() => setInterval(() => {}, 1000));
    yield result();
  }
};""",
}
IDENTITY = "frontend/src/app/services/build-identity.ts"


class QuickWarmTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.base = Path(temp.name)
        self.repo = self.base / "repo"
        self.warm = self.base / "warm copy"
        self.first_change = self.base / "first-change"
        self.first_change.touch()
        self.env = dict(os.environ, QUICK_WARM_DIR=str(self.warm), QUICK_WARM_TIMEOUT="30",
                        FIRST_CHANGE=str(self.first_change), CALLS=str(self.base / "calls"),
                        GIT_AUTHOR_NAME="Test", GIT_AUTHOR_EMAIL="test@example.invalid",
                        GIT_COMMITTER_NAME="Test", GIT_COMMITTER_EMAIL="test@example.invalid")
        for name, text in PACKAGES.items():
            self.write(f"frontend/node_modules/{name}", text)
        for name in ("quick-warm.sh", "quick-warm.mjs", "quick-check.sh"):
            self.write(f"scripts/{name}", (SCRIPTS / name).read_text())
        # The normal build of the short check leaves a trace. Its later steps do nothing.
        self.write("scripts/npm-frontend.sh", """
echo "$*" >> "$CALLS"
if [[ $* == 'run build' ]]; then mkdir -p frontend/dist/frontend/browser; echo normal > frontend/dist/frontend/browser/main.ts; fi
""")
        self.write("scripts/find-free-port.mjs", "console.log(1);")
        self.write("frontend/node_modules/@playwright/test/cli.js", "")
        self.write("frontend/.gitignore", "/dist\n")
        self.write("frontend/package-lock.json", "{}")
        self.write("frontend/src/main.ts", "live")
        self.write("frontend/projects/studio-ui-catalogue/src/main.ts", "catalogue")
        self.write(IDENTITY, (SCRIPTS.parent / IDENTITY).read_text())
        self.git("init", "-q")
        self.live = self.commit()
        self.addCleanup(self.warm_command, "stop")

    def write(self, name, text):
        path = self.repo / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text)

    def git(self, *args):
        return subprocess.run(["git", *args], cwd=self.repo, env=self.env, check=True,
                              capture_output=True, text=True).stdout.strip()

    def commit(self):
        self.git("add", "-A", "-f")
        self.git("commit", "-qm", "change")
        return self.git("rev-parse", "HEAD")

    def change(self, text, name="frontend/src/main.ts"):
        self.git("checkout", "-q", "-f", self.live)
        self.write(name, text)
        return self.commit()

    def warm_command(self, *args):
        return subprocess.run(["bash", str(SCRIPTS / "quick-warm.sh"), *args], cwd=self.repo, env=self.env,
                              capture_output=True, text=True, timeout=60)

    def start(self):
        run = self.warm_command("start", self.live)
        self.assertEqual(run.returncode, 0, run.stderr)

    def status(self):
        return self.warm_command("status").stdout.strip()

    def site(self, name):
        path = self.warm / "site" / name
        return path.read_text() if path.exists() else None

    def check(self):
        """One short check of the commit that is checked out."""
        output = Path(tempfile.mkdtemp(dir=self.base))
        calls = self.base / "calls"
        calls.write_text("")
        run = subprocess.run(["bash", "scripts/quick-check.sh"], cwd=self.repo, capture_output=True, text=True,
                             env=dict(self.env, QUICK_OUTPUT_DIR=str(output)), timeout=60)
        report = json.loads((output / "result.json").read_text())
        return run, report, calls.read_text().splitlines().count("run build"), output

    def processes(self):
        """Every process that got the folder of this copy from its environment."""
        found = []
        for entry in Path("/proc").iterdir():
            try:
                if entry.name.isdigit() and int(entry.name) != os.getpid() \
                        and f"QUICK_WARM_DIR={self.warm}\0".encode() in (entry / "environ").read_bytes():
                    found.append((entry / "cmdline").read_bytes())
            except OSError:
                pass
        return found

    def assert_normal(self, reason):
        run, report, builds, output = self.check()
        self.assertEqual(run.returncode, 0, run.stderr)
        self.assertEqual((report["buildMode"], builds), ("normal", 1))
        self.assertIn(reason, run.stderr)
        self.assertEqual((output / "site/main.ts").read_text(), "normal\n")

    def test_ready_only_after_the_internal_change(self):
        self.assertEqual(self.status(), "stopped")
        self.first_change.unlink()
        start = subprocess.Popen(["bash", str(SCRIPTS / "quick-warm.sh"), "start"], cwd=self.repo, env=self.env,
                                 stdout=subprocess.DEVNULL)
        changed = self.warm / "worktree" / IDENTITY
        deadline = time.monotonic() + 30
        while not (changed.exists() and "quickWarmFirstChange" in changed.read_text()):
            self.assertLess(time.monotonic(), deadline)
            time.sleep(0.05)
        for _ in range(5):
            self.assertEqual(self.status(), "preparing")
        self.assertIsNone(start.poll())
        self.first_change.touch()
        self.assertEqual(start.wait(30), 0)
        self.assertEqual(self.status(), f"ready {self.live}")
        self.assertNotIn("quickWarmFirstChange", changed.read_text())

    def test_each_result_belongs_to_its_commit_and_old_files_are_gone(self):
        self.start()
        first, second = self.change("first"), self.change("new", "frontend/src/new.ts")
        for commit, main, new in ((first, "first", None), (second, "live", "new"), (first, "first", None),
                                  (self.live, "live", None)):
            run = self.warm_command("build", commit)
            self.assertEqual(run.returncode, 0, run.stderr)
            self.assertEqual((self.site("main.ts"), self.site("new.ts")), (main, new))
            self.assertIn(f'"{commit}"', self.site("app/services/build-identity.ts"))
            self.assertEqual(self.site("catalogue/main.ts"), "catalogue")
            self.assertIsNone(self.site("licences.txt"))
            self.assertEqual(self.status(), f"ready {commit}")

    def test_two_requests_at_once_never_share_a_result(self):
        self.start()
        commits = [self.change("one"), self.change("two")]
        runs = [subprocess.Popen(["bash", str(SCRIPTS / "quick-warm.sh"), "build", commit, str(self.base / commit)],
                                 cwd=self.repo, env=self.env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                for commit in commits]
        codes = [run.wait(30) for run in runs]
        self.assertIn(0, codes)
        for commit, code, text in zip(commits, codes, ("one", "two")):
            self.assertIn(code, (0, 3))
            if code == 0:
                self.assertEqual((self.base / commit / "main.ts").read_text(), text)

    def test_the_short_check_uses_a_ready_copy(self):
        self.start()
        self.change("quick")
        run, report, builds, output = self.check()
        self.assertEqual(run.returncode, 0, run.stderr)
        self.assertEqual((report["buildMode"], builds), ("warm", 0))
        self.assertEqual((output / "site/main.ts").read_text(), "quick")

    def test_normal_build_without_the_setting_and_for_local_changes(self):
        self.start()
        self.write("frontend/src/main.ts", "not committed")
        self.assertEqual(self.check()[1]["buildMode"], "normal")
        self.git("checkout", "-q", "-f", self.live)
        self.env["QUICK_WARM_DIR"] = ""
        self.assertEqual(self.check()[1]["buildMode"], "normal")
        self.env["QUICK_WARM_DIR"] = str(self.warm)

    def test_normal_build_when_the_copy_is_not_ready(self):
        self.start()
        self.assertEqual(self.warm_command("stop").returncode, 0)
        self.assert_normal("The copy is not ready.")

    def test_normal_build_when_the_copy_is_busy(self):
        self.start()
        slow = self.change("SLOW")
        self.env["QUICK_WARM_TIMEOUT"] = "10"
        first = subprocess.Popen(["bash", str(SCRIPTS / "quick-warm.sh"), "build", slow], cwd=self.repo, env=self.env,
                                 stderr=subprocess.DEVNULL)
        while self.status() != "busy":
            self.assertIsNone(first.poll())
        self.assert_normal("The copy is busy.")
        # The first caller gives up after the limit, but the running build is still at work.
        self.assertEqual(first.wait(30), 3)
        self.assert_normal("The copy is busy.")

    def test_normal_build_for_other_package_files(self):
        self.start()
        self.change('{"new": 1}', "frontend/package-lock.json")
        self.assert_normal("The commit has other package or build files.")
        self.assertEqual(self.warm_command("build", "HEAD").returncode, 4)
        self.assertEqual(self.status(), f"ready {self.live}")

    def test_normal_build_when_the_build_program_fails(self):
        self.start()
        self.change("CRASH")
        self.assert_normal("The build program failed.")
        self.assertEqual(self.status(), "stopped")

    def test_normal_build_after_the_limit(self):
        self.start()
        self.change("SLOW")
        self.env["QUICK_WARM_TIMEOUT"] = "2"
        self.assert_normal("The copy has no result after 2 seconds.")

    def test_an_error_in_the_code_is_red_once_and_the_copy_goes_on(self):
        self.start()
        wrong = self.change("SYNTAX ERROR")
        run, report, builds, output = self.check()
        self.assertEqual((run.returncode, builds), (1, 0))
        self.assertIn("main.ts: this is wrong", run.stderr)
        self.assertEqual((report["buildMode"], [step["result"] for step in report["steps"]]), ("warm", ["failed"]))
        self.assertFalse((output / "site").exists())
        self.assertEqual(self.status(), f"ready {wrong}")
        self.assertEqual(self.warm_command("build", self.live).returncode, 0)
        self.assertEqual(self.site("main.ts"), "live")

    def test_stop_ends_every_process_also_during_the_start(self):
        self.start()
        self.assertTrue(self.processes())
        self.warm_command("stop")
        self.assertEqual(self.processes(), [])
        self.first_change.unlink()
        start = subprocess.Popen(["bash", str(SCRIPTS / "quick-warm.sh"), "start"], cwd=self.repo, env=self.env,
                                 stderr=subprocess.DEVNULL)
        while self.status() != "preparing":
            self.assertIsNone(start.poll())
        self.warm_command("stop")
        self.assertEqual(start.wait(30), 3)
        self.assertEqual(self.processes(), [])

    def test_the_copy_ends_with_its_owner(self):
        owner = subprocess.Popen(["sleep", "60"])
        self.addCleanup(owner.kill)
        self.env["QUICK_WARM_OWNER_PID"] = str(owner.pid)
        self.start()
        owner.kill()
        owner.wait()
        deadline = time.monotonic() + 10
        while self.processes() and time.monotonic() < deadline:
            time.sleep(0.1)
        self.assertEqual(self.processes(), [])

    def test_a_folder_with_other_files_is_left_alone(self):
        (self.warm / "worktree").mkdir(parents=True)
        run = self.warm_command("start")
        self.assertEqual(run.returncode, 2)
        self.warm_command("stop")
        self.assertTrue((self.warm / "worktree").exists())


if __name__ == "__main__":
    unittest.main()
