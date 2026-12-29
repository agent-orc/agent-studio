"""Exercise studio-quick against a local Studio, without a real host, Docker or a real token."""

import fcntl
import gzip
import hashlib
from http.client import HTTPConnection
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import io
import json
import os
from pathlib import Path
import re
import signal
import subprocess
import sys
import tarfile
import tempfile
import threading
import time
import unittest

sys.dont_write_bytecode = True
SCRIPT = Path(__file__).resolve().parents[1] / "studio-quick"
UNIT = SCRIPT.parents[2] / "systemd/studio-quick.service"
# Shaped like no real credential.
TOKEN = "test-" + "x" * 8


def page(name):
    return f'<html><head></head><body><app-root></app-root><script src="main-{name}.js" type="module"></script></body></html>'


def interface(name):
    """The files of one version, as the short check packs them."""
    return {"index.html": page(name), f"main-{name}.js": f"start('{name}')", f"assets/part-{name}.js": f"part {name}"}


def pack(files, *extra):
    """site.tar.gz with folder entries and any further members. The same files always give the same digest."""
    output = io.BytesIO()
    with gzip.GzipFile(fileobj=output, mode="wb", mtime=0) as packed, tarfile.open(fileobj=packed, mode="w") as archive:
        for folder in sorted({str(Path(name).parent) for name in files} - {"."}):
            member = tarfile.TarInfo(folder + "/")
            member.type = tarfile.DIRTYPE
            archive.addfile(member)
        for name, content in files.items():
            member = tarfile.TarInfo(name)
            member.size, member.mode = len(content), 0o600
            archive.addfile(member, io.BytesIO(content.encode()))
        for member in extra:
            archive.addfile(member)
    return output.getvalue()


class Studio:
    """The routes of the program, and the public address of the interface in front of `serve`."""

    def __init__(self, serve, lock):
        self.serve, self.lock = serve, lock
        self.jobs, self.reports, self.sites, self.public = [], [], {}, []
        self.refuse_switch, self.unlocked, self.keeps_busy = False, False, False
        studio = self

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *args):
                pass

            def answer(self, status, body=b"", kind="application/json"):
                self.send_response(status)
                if self.path == "/healthz":
                    self.send_header("X-Agent-Studio-Commit", studio.commit)
                self.send_header("Content-Type", kind)
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

            def allowed(self):
                if self.headers["Authorization"] == f"Bearer {TOKEN}":
                    return True
                self.answer(401)
                return False

            def do_POST(self):
                body = json.loads(self.rfile.read(int(self.headers["Content-Length"] or 0)) or "null")
                if not self.allowed():
                    return
                if getattr(studio, "silent", False):
                    return self.answer(503)
                if self.path == "/api/instance/quick/claim":
                    return self.answer(200, json.dumps(studio.jobs[0]).encode()) if studio.jobs else self.answer(204)
                studio.reports.append(body)
                studio.unlocked |= studio.can_lock()
                if body["state"] == "switching" and studio.refuse_switch:
                    return self.answer(409)
                if body["state"] not in ("switching", "trial", "waiting", "restart") and not (body["state"] == "busy" and studio.keeps_busy):
                    studio.jobs.pop(0)
                self.answer(200, b"{}")

            def do_GET(self):
                if self.path == "/healthz":
                    return self.answer(200, b"healthy")
                if self.path.endswith("/bundle") and self.allowed():
                    return self.answer(200, b"checked bundle")
                if self.path.startswith("/api/instance/quick/"):
                    if self.allowed():
                        site = studio.sites.get(studio.jobs[0]["siteSha256"])
                        self.answer(200, site, "application/gzip") if site else self.answer(410)
                    return
                studio.public.append((self.path, self.headers["Authorization"]))
                self.answer(*studio.serve(self.path))

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.url = f"http://127.0.0.1:{self.server.server_port}"
        threading.Thread(target=self.server.serve_forever, daemon=True).start()

    def can_lock(self):
        if not self.lock.exists():
            return False
        with self.lock.open("rb") as lock:
            try:
                fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
                return True
            except BlockingIOError:
                return False

    def offer(self, site, previous=None, kind="switch", digest=None):
        """Queue a job for the archive, or for no link. Returns the digest."""
        digest = digest or (hashlib.sha256(site).hexdigest() if site else None)
        if site:
            self.sites[digest] = site
        self.jobs.append({"id": f"job-{len(self.reports)}", "kind": kind, "cardKey": "AGT-1", "siteSha256": digest,
                          "previousSiteSha256": previous, "expectedLiveCommit": "a" * 40})
        return digest

    def close(self):
        self.server.shutdown()
        self.server.server_close()


class Host:
    """The folders of a Studio host in a temporary directory."""

    def __init__(self, root):
        self.live, self.state, self.journal = root / "web-live", root / "state", root / "journal"
        for folder in (self.live, self.state, self.journal):
            folder.mkdir()
        self.lock = self.journal / "lock"
        self.lock.touch()
        self.config = root / "studio-deploy.json"

    def start(self, studio, *args, token=TOKEN):
        self.config.write_text(json.dumps({"studioUrl": studio.url, "journalDirectory": str(self.journal)}))
        return subprocess.Popen([SCRIPT, "--config", self.config, "--web-live", self.live, *args], text=True,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                env={"PATH": os.environ["PATH"], "STUDIO_QUICK_TOKEN": token, "STATE_DIRECTORY": str(self.state)})

    def once(self, studio, **options):
        process = self.start(studio, "--once", **options)
        output, _ = process.communicate(timeout=60)
        return process.returncode, output

    @property
    def link(self):
        try:
            return os.readlink(self.live / "current")
        except FileNotFoundError:
            return None


class QuickTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.host = Host(Path(scratch.name))
        self.image = {name: content.encode() for name, content in interface("IMAGEAAA").items()}
        self.wrong = None
        self.studio = Studio(self.serve, self.host.lock)
        self.addCleanup(self.studio.close)

    def serve(self, path):
        """Like Caddyfile.frontend: the linked version, then the image, then the start page."""
        name = path.lstrip("/") or "index.html"
        if self.wrong and self.host.link == self.wrong[0] and name.startswith(self.wrong[1]):
            return 200, self.wrong[2], "text/javascript" if name.endswith(".js") else "text/html"
        linked = self.host.live / "current" / name
        content = linked.read_bytes() if linked.is_file() else self.image.get(name)
        if content is None:
            return self.serve("/")
        return 200, content, "text/javascript" if name.endswith(".js") else "text/html"

    def run_job(self, *states, reason=None, code=0):
        returned, output = self.host.once(self.studio)
        self.assertEqual((returned, [report["state"] for report in self.studio.reports]), (code, list(states)), output)
        if reason is not None:
            self.assertEqual(self.studio.reports[-1]["reason"], reason)
        self.assertNotIn(TOKEN, output)
        self.assertEqual([auth for _, auth in self.studio.public if auth], [])
        # Studio hears the result while nothing else can start a deploy, and afterwards the lock is free.
        self.assertTrue(self.studio.can_lock())
        self.assertEqual(sorted(path.name for path in self.host.state.iterdir()), [])
        self.assertFalse((self.host.live / ".quick-staged").exists())
        return output

    def live(self, name):
        digest = self.studio.offer(pack(interface(name)), self.host.link)
        self.run_job("switching", "succeeded")
        self.studio.reports.clear()
        self.assertEqual(self.host.link, digest)
        return digest

    def test_short_server_reports_survive_a_minute_without_the_api(self):
        self.studio.offer(None)
        job = self.studio.jobs[0]
        job.update(id="a" * 32, serverCommit="b" * 40, previousServerCommit="a" * 40, baseCommit="a" * 40,
                   shortCheck={"runId": "check", "steps": [{"name": step, "result": "passed"} for step in
                               ["server", "affected", "build", "templates", "pages"]]})
        self.studio.commit = job["previousServerCommit"]
        state = self.host.state
        folder = state / job["id"]
        request = state / "pending"
        self.assertEqual(self.host.once(self.studio), (0, ""))
        self.assertEqual(json.loads(request.read_text())["commit"], job["serverCommit"])
        self.assertEqual((folder / "commit.bundle").read_bytes(), b"checked bundle")
        # Stand-in for the installed script. Each host round starts a fresh reporter process.
        stand_in = state / "deploy"
        stand_in.write_text("#!/bin/sh\nset -eu\nfor step in trial waiting restart; do touch \"$1/$step\"; done\n")
        subprocess.run(["sh", stand_in, folder], check=True)
        self.assertEqual(self.host.once(self.studio)[0], 0)
        self.assertTrue((folder / "restart.sent").exists())
        self.studio.silent = True
        (folder / "ended").write_text('{"result":"success"}')
        request.unlink()
        since = time.monotonic()
        self.assertEqual(self.host.once(self.studio)[0], 1)
        time.sleep(max(0, 60 - (time.monotonic() - since)))
        self.assertTrue((folder / "ended").exists())
        self.studio.silent = False
        self.studio.commit = job["serverCommit"]
        self.assertEqual(self.host.once(self.studio)[0], 0)
        self.assertEqual([report["state"] for report in self.studio.reports],
                         ["switching", "trial", "waiting", "restart", "succeeded"])
        self.assertEqual(self.studio.reports[-1]["serverCommit"], job["serverCommit"])
        self.assertFalse(folder.exists())

    def test_a_change_goes_live_and_open_tabs_keep_the_files_of_the_version_before(self):
        first = self.live("QUICKAAA")
        second = self.studio.offer(pack(interface("QUICKBBB")), first)
        self.run_job("switching", "succeeded")
        self.assertEqual([report["currentSiteSha256"] for report in self.studio.reports], [first, second])
        self.assertFalse(self.studio.unlocked)
        folder = self.host.live / second
        self.assertEqual((folder / "index.html").read_text(), page("QUICKBBB"))
        self.assertEqual((folder / "assets/part-QUICKAAA.js").read_text(), "part QUICKAAA")
        self.assertEqual({oct(path.stat().st_mode & 0o777) for path in folder.rglob("*") if path.is_file()}, {"0o644"})
        self.assertEqual({oct(path.stat().st_mode & 0o777) for path in (folder, folder / "assets")}, {"0o755"})
        self.assertEqual((self.host.live / first / "index.html").read_text(), page("QUICKAAA"))
        self.assertEqual(self.studio.public[-1][0], "/main-QUICKBBB.js")

    def test_an_archive_that_is_not_safe_or_not_the_checked_one_changes_nothing(self):
        old = self.live("QUICKAAA")

        def member(name, kind=tarfile.REGTYPE, target=""):
            entry = tarfile.TarInfo(name)
            entry.type, entry.linkname = kind, target
            return entry

        files = interface("QUICKBBB")
        outside, link = "The built files name a path outside their folder.", "The built files contain a link or a special file."
        cases = {
            "wrong digest": (pack(files), "0" * 64, "The built files do not have the checked digest."),
            "path outside": (pack(files, member("../outside.js")), None, outside),
            "hidden path outside": (pack(files, member("assets/../../outside.js")), None, outside),
            "absolute path": (pack(files, member("/outside.js")), None, outside),
            "symbolic link": (pack(files, member("extra", tarfile.SYMTYPE, "/etc")), None, link),
            "hard link": (pack(files, member("extra", tarfile.LNKTYPE, "index.html")), None, link),
            "device": (pack(files, member("extra", tarfile.CHRTYPE)), None, link),
            "same file twice": (pack(files, member("index.html")), None, "The built files are not a readable archive."),
            "no archive": (b"no archive", None, "The built files are not a readable archive."),
            "no start page": (pack({"main-QUICKBBB.js": "x"}), None, "The built files have no start page with a main script."),
            "no main script": (pack({"index.html": page("QUICKBBB")}), None, "The built files have no start page with a main script."),
        }
        for name, (site, digest, reason) in cases.items():
            with self.subTest(name):
                self.studio.reports.clear()
                self.studio.offer(site, old, digest=digest)
                self.run_job("failed", reason=reason)
                self.assertEqual(self.host.link, old)
                self.assertEqual({path.name for path in self.host.live.iterdir()}, {"current", old})
                self.assertFalse(any(self.host.live.parent.rglob("outside.js")))

    def test_files_that_studio_no_longer_has_change_nothing(self):
        self.studio.offer(None, digest="1" * 64)
        self.run_job("failed", reason="Studio no longer has the built files.")
        self.assertIsNone(self.host.link)

    def test_a_running_or_interrupted_deploy_ends_the_job(self):
        self.studio.offer(pack(interface("QUICKAAA")))
        with self.host.lock.open("a") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX)
            returned, _ = self.host.once(self.studio)
        self.assertEqual((returned, self.studio.reports), (0, [
            {"state": "busy", "currentSiteSha256": None, "reason": "A deploy is running."}]))

        self.studio.reports.clear()
        self.studio.offer(pack(interface("QUICKAAA")))
        (self.host.journal / "switch-pending").write_text("journal\n")
        self.run_job("busy", reason="A deploy is running.")

        self.studio.reports.clear()
        self.studio.offer(pack(interface("QUICKAAA")))
        self.host.lock.unlink()
        self.host.once(self.studio)
        self.assertEqual(self.studio.reports[0]["reason"], "The deploy lock cannot be read: No such file or directory.")
        self.assertFalse(self.host.lock.exists())
        self.assertEqual(list(self.host.live.iterdir()), [])

    def test_a_begun_job_that_stays_open_waits_for_the_lock_without_a_burst_of_questions(self):
        self.studio.keeps_busy = True
        self.studio.offer(pack(interface("QUICKAAA")))
        with self.host.lock.open("a") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX)
            process = self.host.start(self.studio)
            self.addCleanup(process.stdout.close)
            self.addCleanup(process.wait)
            self.addCleanup(process.kill)
            self.assertIn("switch busy", process.stdout.readline())
            time.sleep(1)
            self.assertEqual([report["state"] for report in self.studio.reports], ["busy"])
        self.assertIn("switch succeeded", process.stdout.readline())

    def test_studio_can_stop_the_job_before_the_link_changes(self):
        old = self.live("QUICKAAA")
        self.studio.offer(pack(interface("QUICKBBB")), old)
        self.studio.refuse_switch = True
        self.run_job("switching")
        self.assertEqual(self.host.link, old)

    def test_a_wrong_answer_after_the_switch_sets_the_link_before_again(self):
        for case, (file, answer, reason) in {
            "old start page": ("index.html", page("OLDCACHE").encode(), "The public address does not show the new start page."),
            "old main script": ("main-", b"old", "The public address does not serve the new main script."),
            "no start page": ("index.html", b"down", "The public address does not show the start page of Studio."),
        }.items():
            for name in (None, "QUICKAAA"):
                with self.subTest(case, before=name):
                    self.wrong = None
                    old = self.live(name) if name else None
                    new = self.studio.offer(pack(interface("QUICKBBB")), old)
                    self.wrong = (new, file, answer)
                    self.run_job("switching", "failed", reason=reason)
                    self.assertEqual((self.host.link, self.studio.reports[-1]["currentSiteSha256"]), (old, old))
                    self.studio.reports.clear()
            (self.host.live / "current").unlink()

    def test_a_job_that_was_stopped_after_the_switch_ends_well(self):
        digest = self.live("QUICKAAA")
        self.studio.offer(pack(interface("QUICKAAA")))
        self.run_job("switching", "succeeded")
        self.assertEqual(self.host.link, digest)

    def test_a_take_back_returns_to_the_version_before_and_then_to_no_link(self):
        first, second = self.live("QUICKAAA"), self.live("QUICKBBB")
        self.studio.offer(None, second, "take-back", digest=first)
        self.run_job("switching", "succeeded")
        self.assertEqual(self.host.link, first)

        self.studio.reports.clear()
        self.studio.offer(None, first, "take-back")
        self.run_job("switching", "succeeded")
        self.assertEqual((self.host.link, self.studio.reports[-1]["currentSiteSha256"]), (None, None))
        self.assertTrue((self.host.live / first).is_dir())

    def test_a_red_change_does_not_come_back_when_its_take_back_cannot_be_checked(self):
        first, second = self.live("QUICKAAA"), self.live("QUICKBBB")
        self.studio.offer(None, second, "take-back", digest=first)
        self.wrong = (first, "index.html", b"down")
        self.run_job("switching", "failed", reason="The public address does not show the start page of Studio.")
        self.assertEqual(self.host.link, first)

    def test_without_work_or_with_a_wrong_token_nothing_changes(self):
        self.run_job()
        self.studio.offer(pack(interface("QUICKAAA")))
        returned, output = self.host.once(self.studio, token="other")
        self.assertEqual((returned, output.strip()), (1, "Studio answers with 401"))
        self.assertEqual((self.studio.reports, list(self.host.live.iterdir())), ([], []))

    def test_a_stop_signal_ends_the_program_between_two_jobs(self):
        self.studio.offer(pack(interface("QUICKAAA")))
        process = self.host.start(self.studio)
        self.addCleanup(process.stdout.close)
        self.addCleanup(process.kill)
        self.assertIn("switch succeeded", process.stdout.readline())
        process.send_signal(signal.SIGTERM)
        self.assertEqual(process.wait(timeout=10), 0)

    def test_the_token_goes_only_to_https_or_this_machine(self):
        for url in ("http://studio.example", "https://user@studio.example", "https://studio.example/path", "ftp://studio.example"):
            self.studio.url, address = url, self.studio.url
            returned, output = self.host.once(self.studio)
            self.studio.url = address
            self.assertNotEqual(returned, 0)
            self.assertIn("studioUrl must be an https address without a path", output)


class UnitTests(unittest.TestCase):
    def setUp(self):
        self.text = UNIT.read_text()
        self.settings = {}
        for line in self.text.splitlines():
            if line and line[0] not in "#[":
                name, value = line.split("=", 1)
                self.settings.setdefault(name, []).append(value)

    def test_the_server_unit_uses_the_installed_scripts_and_the_deploy_account(self):
        template = (UNIT.parent / "studio-quick-server@.service").read_text()
        self.assertIn("User=studio-deploy", template)
        self.assertIn("/current/deploy/compose/scripts/studio-deploy --server-only --commit %i --short-check", template)
        self.assertIn("studio-quick-server-dispatch.service", (UNIT.parent / "studio-quick-server.path").read_text())
        self.assertNotIn("docker.sock", template)

    def test_account_and_rights(self):
        settings = self.settings
        self.assertEqual(settings["User"], ["studio-deploy"])
        for name in ("Group", "SupplementaryGroups", "AmbientCapabilities", "PermissionsStartOnly"):
            self.assertNotIn(name, settings)
        # The account is in the group docker for other units. This one can reach neither Docker nor sudo.
        self.assertIn("-/run/docker.sock", settings["InaccessiblePaths"][0].split())
        self.assertEqual((settings["NoNewPrivileges"], settings["CapabilityBoundingSet"]), (["true"], [""]))
        self.assertNotRegex(self.text.replace("no sudo rule", ""), r"(?i)sudo|ExecStartPre|=\+|=!")
        sudoers = (UNIT.parent / "studio-deploy-prepare.sudoers").read_text()
        self.assertNotIn("studio-quick", sudoers)

    def test_only_two_folders_are_writable(self):
        settings = self.settings
        self.assertEqual(settings["ProtectSystem"], ["strict"])
        self.assertEqual(settings["ReadWritePaths"], ["/srv/agent-studio/data/web-live"])
        self.assertEqual(settings["StateDirectory"], ["agent-studio-quick"])
        for name in ("CacheDirectory", "LogsDirectory", "RuntimeDirectory", "BindPaths"):
            self.assertNotIn(name, settings)
        start = settings["ExecStart"][0].split()
        self.assertEqual(start[start.index("--web-live") + 1], settings["ReadWritePaths"][0])
        self.assertTrue(start[0].endswith("/deploy/compose/scripts/studio-quick"))
        self.assertEqual(settings["EnvironmentFile"], ["/etc/agent-studio/studio-quick.env"])

    def test_it_asks_every_five_seconds_and_runs_until_it_is_stopped(self):
        self.assertRegex(SCRIPT.read_text(), r"(?m)^POLL_SECONDS = 5$")
        self.assertEqual((self.settings["Restart"], self.settings["WantedBy"]), (["always"], ["multi-user.target"]))


if __name__ == "__main__":
    unittest.main()
