"""Run the actual entry point in a small checkout with a stand-in for each command."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
import unittest.mock


class QuickCheckTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        scripts = self.root / "scripts"
        scripts.mkdir()
        shutil.copy(Path(__file__).with_name("quick-check.sh"), scripts)
        (scripts / "npm-frontend.sh").write_text("""
set -eu
echo "$*" >> calls
if [[ $* == 'run build' ]]; then
    mkdir -p frontend/dist/frontend/browser
    echo Studio > frontend/dist/frontend/browser/index.html
fi
[[ $* != "$FAIL_COMMAND" ]]
""")
        node = self.root / "node"
        node.write_text("""#!/bin/bash
set -eu
if [[ $1 == scripts/find-free-port.mjs ]]; then
    echo 12345
    exit 0
fi
[[ $2 == test && $3 == --config=frontend/playwright.quick.config.ts ]] || exit 3
echo pages >> calls
mkdir "$QUICK_OUTPUT_DIR/pages"
touch "$QUICK_OUTPUT_DIR/pages/board-1440.png"
[[ $FAIL_COMMAND != pages ]]
""")
        node.chmod(0o755)
        self.output = self.root / "check output"
        self.output.mkdir()

    def run_check(self, directory=None, fail=""):
        env = dict(os.environ, PATH=f"{self.root}:{os.environ['PATH']}", FAIL_COMMAND=fail)
        env.pop("QUICK_OUTPUT_DIR", None)
        if directory is not None:
            env["QUICK_OUTPUT_DIR"] = str(directory)
        return subprocess.run(["bash", "scripts/quick-check.sh"], cwd=self.root, env=env,
                              capture_output=True, text=True, timeout=10)

    def test_red_selected_server_class_stops_before_the_pages(self):
        dotnet = self.root / "dotnet"
        dotnet.write_text('#!/bin/sh\necho "$*" >> calls\n[ "$1" = build ]\n')
        dotnet.chmod(0o755)
        test = 'dotnet test backend.Tests --no-build --filter "FullyQualifiedName~TitleTests"'
        with unittest.mock.patch.dict(os.environ, QUICK_SERVER_TESTS=test):
            run = self.run_check(self.output)
        self.assertEqual(run.returncode, 1, run.stderr)
        self.assertIn("FullyQualifiedName~TitleTests", (self.root / "calls").read_text())
        steps = json.loads((self.output / "result.json").read_text())["steps"]
        self.assertEqual([(item["name"], item["result"]) for item in steps],
                         [("server", "passed"), ("affected", "failed")])
        self.assertFalse((self.output / "site").exists())

    def test_invalid_directory(self):
        (self.output / ".existing").touch()
        for directory in (None, "", "missing", self.output, self.root / "node"):
            with self.subTest(directory=directory):
                run = self.run_check(directory)
                self.assertEqual(run.returncode, 2)
                self.assertIn("QUICK_OUTPUT_DIR", run.stderr)
                self.assertFalse((self.root / "calls").exists())

    def test_stop_at_first_failure_and_keep_captures(self):
        commands = ["run build", "run lint:templates", "pages"]
        names = ["build", "templates", "pages"]
        for failed in [0, 1, 2, None]:
            with self.subTest(failed=failed):
                folder = self.output / str(failed)
                folder.mkdir()
                run = self.run_check(folder, commands[failed] if failed is not None else "")
                self.assertEqual(run.returncode, int(failed is not None), run.stderr)
                if failed is not None:
                    self.assertIn(f"quick-check failed: {names[failed]}", run.stderr.splitlines())
                end = failed + 1 if failed is not None else len(names)
                calls = self.root / "calls"
                self.assertEqual(calls.read_text().splitlines(), commands[:end])
                calls.unlink()
                steps = json.loads((folder / "result.json").read_text())["steps"]
                self.assertEqual([step["name"] for step in steps], names[:end])
                for index, step in enumerate(steps):
                    self.assertEqual(step["result"], "failed" if index == failed else "passed")
                    self.assertGreaterEqual(step["durationMs"], 0)
                self.assertEqual((folder / "pages/board-1440.png").exists(), end == 3)
                self.assertEqual((folder / "site/index.html").exists(), failed is None)


if __name__ == "__main__":
    unittest.main()
