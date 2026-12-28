#!/usr/bin/env python3
"""Switch the Studio interface in a running web server (AGT-5569, AGT-5570).

Runs the real Caddyfile.frontend in a Caddy container and sets and removes the
link web-live/current with the functions of studio-deploy, while requests run.
Then the program studio-quick does its jobs in front of the same web server.
Needs Docker, or a Caddy binary in CADDY_BIN, which gets the same file with the
folders and the port of the test. monolith-networked-edge.test.sh runs this file too.
"""

from http.client import HTTPConnection
import os
from pathlib import Path
import runpy
import socket
import subprocess
import sys
import tempfile
import threading
import time
import unittest

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[1]
CADDYFILE = ROOT / "deploy/compose/monolith-networked/Caddyfile.frontend"
CADDY_IMAGE = os.environ.get("CADDY_IMAGE", "caddy:2-alpine")
CADDY_BIN = os.environ.get("CADDY_BIN")
DEPLOY = runpy.run_path(str(ROOT / "deploy/compose/scripts/studio-deploy"))
QUICK = runpy.run_path(str(ROOT / "deploy/compose/scripts/tests/studio-quick.test.py"))
DIGEST = "1" * 64
# From the question of the program to the new start page (AGT-5570).
SWITCH_SECONDS = 15
SECURITY_HEADERS = {
    "Content-Security-Policy": "default-src 'self'; script-src 'self' 'unsafe-inline'; "
    "style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; "
    "media-src 'self' data: blob:; connect-src 'self' wss://generativelanguage.googleapis.com; frame-src 'self'; "
    "worker-src 'self'; object-src 'none'; "
    "base-uri 'self'; form-action 'self' https://github.com; frame-ancestors 'self'",
    "X-Frame-Options": "SAMEORIGIN",
    "Cross-Origin-Opener-Policy": "same-origin",
    "Permissions-Policy": "camera=(), microphone=(self), geolocation=(), payment=(), usb=()",
    "Referrer-Policy": "same-origin",
    "X-Content-Type-Options": "nosniff",
}


def docker(*args):
    return subprocess.run(["docker", *map(str, args)], check=True, text=True, stdout=subprocess.PIPE).stdout.strip()


class WebServer(unittest.TestCase):
    """The web server of the interface with an image, files for open tabs and web-live."""

    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        root = Path(scratch.name)
        root.chmod(0o755)
        self.live = root / "web-live"
        self.write(root / "studio", {
            "index.html": "image shell", "main-IMAGEAAA.js": "image part", "favicon.ico": "image icon",
            "catalogue/index.html": "image catalogue"})
        self.write(root / "retained", {"index.html": "earlier shell", "chunk-EARLIERA.js": "earlier part"})
        self.live.mkdir()
        if CADDY_BIN:
            self.start_binary(root)
        else:
            self.start_container(root)
        for _ in range(100):
            try:
                self.get("/")
                break
            except OSError:
                time.sleep(0.1)
        else:
            self.fail("the web server did not start")

    def start_container(self, root):
        self.name = f"live-interface-test-{os.getpid()}"
        self.addCleanup(subprocess.run, ["docker", "rm", "-f", self.name], stdout=subprocess.DEVNULL)
        docker("run", "-d", "--name", self.name, "-p", "127.0.0.1::8080",
               "-v", f"{CADDYFILE}:/etc/caddy/Caddyfile:ro", "-v", f"{root / 'studio'}:/srv/studio:ro",
               "-v", f"{root / 'retained'}:/srv/retained:ro", "-v", f"{self.live}:/srv/live:ro", CADDY_IMAGE)
        self.port = int(docker("port", self.name, "8080/tcp").splitlines()[0].rsplit(":", 1)[1])
        self.started = self.start_time()

    def start_binary(self, root):
        with socket.socket() as probe:
            probe.bind(("127.0.0.1", 0))
            self.port = probe.getsockname()[1]
        text = CADDYFILE.read_text()
        for old, new in (("\n:8080 {", f"\nhttp://127.0.0.1:{self.port} {{"), ("root /srv/live/", f"root {self.live}/"),
                         ("root /srv/studio", f"root {root / 'studio'}"), ("root /srv/retained", f"root {root / 'retained'}"),
                         ("{\n    #", "{\n    admin off\n    #")):
            self.assertIn(old, text)
            text = text.replace(old, new, 1 if "admin" in new else -1)
        (root / "Caddyfile").write_text(text)
        self.process = subprocess.Popen([CADDY_BIN, "run", "--config", root / "Caddyfile", "--adapter", "caddyfile"],
                                        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                        env={"HOME": str(root), "PATH": os.environ["PATH"]})
        self.addCleanup(self.process.wait)
        self.addCleanup(self.process.terminate)
        self.started = self.start_time()

    def start_time(self):
        """Changes with every restart of the web server."""
        if CADDY_BIN:
            return self.process.pid if self.process.poll() is None else None
        return docker("inspect", "-f", "{{.State.StartedAt}}", self.name)

    @staticmethod
    def write(folder, files):
        for name, content in files.items():
            path = folder / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(content)

    def get(self, path):
        connection = HTTPConnection("127.0.0.1", self.port, timeout=10)
        try:
            connection.request("GET", path)
            response = connection.getresponse()
            return response.status, response.read().decode(), response.headers
        finally:
            connection.close()


class LiveInterfaceTests(WebServer):
    def assert_interface(self, shell, files):
        for path in ("/", "/index.html", "/tasks/AGT-1", "/catalogue", "/catalogue/"):
            status, body, headers = self.get(path)
            self.assertEqual((status, body, headers.get_all("Cache-Control")), (200, shell, ["no-cache"]), path)
            self.assert_security(headers)
        for path, content in files.items():
            status, body, headers = self.get(path)
            self.assertEqual((status, body), (200, content), path)
            self.assertIsNone(headers["Cache-Control"], path)
            self.assert_security(headers)

    def assert_security(self, headers):
        for name, value in SECURITY_HEADERS.items():
            self.assertEqual(headers.get_all(name), [value])

    def test_switch_and_way_back_without_a_restart(self):
        image = {"/main-IMAGEAAA.js": "image part", "/favicon.ico": "image icon", "/catalogue/index.html": "image catalogue",
                 # A file of an earlier version, for a tab that is still open.
                 "/chunk-EARLIERA.js": "earlier part"}
        # Without a link.
        self.assert_interface("image shell", image)
        self.assertEqual(self.get("/main-QUICKAAA.js")[1], "image shell")

        self.write(self.live / DIGEST, {"index.html": "quick shell", "main-QUICKAAA.js": "quick part",
                                        "favicon.ico": "quick icon"})
        self.assert_interface("image shell", image)

        done, failures, answers = threading.Event(), [], {"/": set(), "/favicon.ico": set(), "/chunk-EARLIERA.js": set()}

        def ask(path):
            while not done.is_set():
                try:
                    status, body, _ = self.get(path)
                    answers[path].add(body)
                    if status != 200:
                        failures.append((path, status))
                except OSError as error:
                    failures.append((path, repr(error)))

        loops = [threading.Thread(target=ask, args=(path,)) for path in answers]
        for loop in loops:
            loop.start()
        try:
            time.sleep(0.2)
            DEPLOY["set_live_link"](self.live, DIGEST)
            self.assert_interface("quick shell", image | {"/main-QUICKAAA.js": "quick part", "/favicon.ico": "quick icon"})
            time.sleep(0.2)
            DEPLOY["set_live_link"](self.live, None)
            self.assert_interface("image shell", image)
            # Many more switches, to meet a request between finding and reading a file.
            for _ in range(500):
                DEPLOY["set_live_link"](self.live, DIGEST)
                time.sleep(0.001)
                DEPLOY["set_live_link"](self.live, None)
                time.sleep(0.001)
        finally:
            done.set()
            for loop in loops:
                loop.join()
        self.assertEqual(failures, [])
        self.assertEqual(answers, {"/": {"image shell", "quick shell"}, "/favicon.ico": {"image icon", "quick icon"},
                                   "/chunk-EARLIERA.js": {"earlier part"}})
        self.assertEqual(self.start_time(), self.started)

    def test_link_without_a_start_page_or_folder_serves_the_image(self):
        self.write(self.live / DIGEST, {"main-QUICKAAA.js": "quick part"})
        for target in (DIGEST, "2" * 64):
            DEPLOY["set_live_link"](self.live, target)
            self.assert_interface("image shell", {"/main-IMAGEAAA.js": "image part"})


class QuickChangeTests(WebServer):
    """The program studio-quick with the real web server. The test is Studio and the public address in front of both."""

    def setUp(self):
        host = tempfile.TemporaryDirectory()
        self.addCleanup(host.cleanup)
        self.host = QUICK["Host"](Path(host.name))
        super().setUp()
        # The program writes the folder that the web server serves.
        self.host.live = self.live
        self.write(self.live.parent / "studio", QUICK["interface"]("IMAGEAAA"))
        self.cached = {}
        self.studio = QUICK["Studio"](self.forward, self.host.lock)
        self.addCleanup(self.studio.close)

    def forward(self, path):
        status, body, headers = self.cached.get(path) or self.get(path)
        return status, body.encode(), headers["Content-Type"]

    def switch(self, name):
        """One question of the program, until the public start page is read again."""
        digest = self.studio.offer(QUICK["pack"](QUICK["interface"](name)), self.host.link)
        started = time.monotonic()
        code, output = self.host.once(self.studio)
        page = self.get("/")[1]
        seconds = time.monotonic() - started
        self.assertEqual(code, 0, output)
        return digest, page, seconds, [report["state"] for report in self.studio.reports]

    def test_a_quick_change_is_the_new_start_page_within_the_time_limit(self):
        self.assertEqual(self.get("/")[1], QUICK["page"]("IMAGEAAA"))
        digest, page, seconds, states = self.switch("QUICKAAA")
        self.assertEqual((page, states), (QUICK["page"]("QUICKAAA"), ["switching", "succeeded"]))
        self.assertEqual(self.get("/main-QUICKAAA.js")[1], "start('QUICKAAA')")
        # An open tab still finds the files of the version before.
        self.assertEqual(self.get("/main-IMAGEAAA.js")[1], "start('IMAGEAAA')")
        self.assertLessEqual(seconds, SWITCH_SECONDS)
        self.assertEqual((self.host.link, self.start_time()), (digest, self.started))

    def test_a_wrong_answer_after_the_switch_ends_on_the_old_interface(self):
        old, *_ = self.switch("QUICKAAA")
        self.studio.reports.clear()
        # A cache before Studio keeps the old start page.
        self.cached["/"] = self.get("/")
        _, page, _, states = self.switch("QUICKBBB")
        self.assertEqual((page, states), (QUICK["page"]("QUICKAAA"), ["switching", "failed"]))
        self.assertEqual(self.studio.reports[-1]["reason"], "The public address does not show the new start page.")
        self.assertEqual((self.host.link, self.start_time()), (old, self.started))
        self.assertEqual(self.get("/main-QUICKAAA.js")[1], "start('QUICKAAA')")


if __name__ == "__main__":
    unittest.main()
