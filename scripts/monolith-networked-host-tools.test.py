#!/usr/bin/env -S python3 -I -S
"""Unprivileged host-tool rehearsal. Run directly with Python 3.12+.

Without arguments all parts run at the same time, each on its own fixture.
Name parts to run only those: preflights, reverse_starts, way_back, stops, shadows, prune.
"""
import json
import os
from pathlib import Path
import stat
import sys
import time


TOOLS = Path(__file__).resolve().parents[1] / "deploy/compose/monolith-networked"
FAKES = {"docker", "mount", "umount", "mountpoint", "findmnt", "systemd-run", "id", "df"}
if Path(sys.argv[0]).name not in FAKES:
    # The fake programs start hundreds of times and need none of these.
    from concurrent.futures import ThreadPoolExecutor
    from functools import partial
    import signal
    import subprocess
    import tempfile
CONTAINERS = ("copy-web", "copy-api", "copy-live", "other-api")


def record_api(root, container, request):
    """Answer like the task API, from the data directory that the container mounts."""
    import hashlib
    options = [line.split(" = ", 1) for line in request.splitlines()]
    options = [(key, json.loads(value)) for key, value in options]
    config, headers = dict(options), [value for key, value in options if key == "header"]
    copy = Path((root / f"{container}.workspace").read_text())
    token, = (value.removeprefix("Authorization: Bearer ") for value in headers if value.startswith("Authorization"))
    assert "X-Forwarded-Proto: https" in headers and "Host: studio.test" in headers
    state = json.loads((copy / ".security/access-state.json").read_text())
    assert state["Users"] == ["owner"], "The access state lost an entry"
    hashes = [entry["SecretHash"] for account in state["ServiceAccounts"] for entry in account["Tokens"]]
    assert hashlib.sha256(token.encode()).hexdigest() in hashes
    path, _, query = config["url"].removeprefix("http://127.0.0.1:5031").partition("?")
    body, stored = json.loads(config.get("data", "null")), copy / "card.json"
    failure = os.getenv("FAIL_REQUEST", "").split()
    if failure[:2] == [container, config["request"]]:
        return "", failure[2]
    if path == "/api/projects":
        return [{"id": "PROJ-001"}, {"id": "PROJ-002"}], 200
    if path == "/api/tasks":
        if body["project"] == "PROJ-001":
            return "", 409
        stored.write_text(json.dumps({"title": body["title"], "prompt": body["promptMarkdown"]}))
        return {"id": body["id"]}, 200
    assert path.startswith("/api/tasks/preflight-") and query == "project=PROJ-002"
    card = json.loads(stored.read_text())
    if path.endswith("/title"):
        card["title"] = body["title"]
    elif path.endswith("/prompt/append"):
        card["prompt"] += body["section"]
    elif (root / "index-warming").exists():
        (root / "index-warming").unlink()
        return {"state": "warming"}, 202
    else:
        prompt = "lost" if os.getenv("LOSE_PROMPT") else card["prompt"]
        return {"info": {"title": card["title"]}, "promptMarkdown": prompt}, 200
    stored.write_text(json.dumps(card))
    return {}, 200


def list_by_label(args, root, names):
    selector = args[args.index("--filter") + 1]
    kind, _, label = selector.partition("=")
    assert kind == "label", f"Invalid Docker filter: {kind}"
    for name in names:
        resource = root / name
        if resource.exists() and resource.read_text() == label:
            print(name)


def fake(program, args, root):
    with (root / "calls").open("a") as calls:
        print(json.dumps([program, *args]), file=calls)
    if program == "id":
        print(0)
    elif program == "df":
        print("Size Available")
        print("100", os.getenv("FREE_PERCENT", "50"))
    elif program == "mount":
        assert args[:3] == ["-t", "overlay", "overlay"]
        paths = dict(part.split("=", 1) for part in args[-2].split(","))
        lower, upper = (Path(paths[key]).stat() for key in ("lowerdir", "upperdir"))
        assert (lower.st_uid, lower.st_gid, lower.st_mode) == (upper.st_uid, upper.st_gid, upper.st_mode)
        assert str(root) in args[-2] and Path(args[-1]).is_relative_to(root)
        if os.getenv("FAIL_MOUNT") == Path(args[-1]).name:
            return 1
        import shutil
        shutil.copytree(paths["lowerdir"], args[-1], dirs_exist_ok=True)
        (Path(args[-1]) / "mounted").touch()
        (Path(args[-1]).with_name("options-" + Path(args[-1]).name)).write_text("rw," + args[-2])
    elif program == "findmnt":
        options = Path(args[-1]).with_name("options-" + Path(args[-1]).name).read_text()
        kind = "overlay"
        if os.getenv("WRONG_MOUNT") == Path(args[-1]).name:
            kind, options = "ext4", "rw,relatime"
        print(json.dumps({"filesystems": [{"fstype": kind, "options": options}]}))
    elif program == "mountpoint":
        return 0 if (Path(args[-1]) / "mounted").exists() else 32
    elif program == "umount":
        if os.getenv("BUSY"):
            return 1
        (Path(args[-1]) / "mounted").unlink()
    elif program == "systemd-run":
        if os.getenv("NO_WATCHDOG"):
            return 1
        (root / "watch").write_text(json.dumps(args[args.index("-I") - 1:]))
    elif args[:2] == ["compose", "config"]:
        assert Path.cwd() == root / "stack"
        print((root / "compose.json").read_text())
    elif args[:2] == ["compose", "ps"]:
        if not os.getenv("NO_LIVE"):
            print("live-" + args[-1])
    elif args[0] == "ps":
        list_by_label(args, root, CONTAINERS)
    elif args[:2] == ["image", "inspect"]:
        if os.getenv("MISSING_IMAGE"):
            return 1
        print("image-id")
    elif args[0] == "inspect":
        if "--size" in args:
            if (root / "fail-size-once").exists():
                (root / "fail-size-once").unlink()
                return 1
            if os.getenv("FAIL_SIZE"):
                return 1
            print(os.getenv("ROOTFS_BYTES", "0"), 0, sep="\n")
        elif "{{.Image}}" in args:
            print("id-of-" + args[-1])
        elif "IPAddress" in args[-2]:
            if (root / "fail-address-once").exists():
                (root / "fail-address-once").unlink()
                return 1
            print("192.0.2.10")
        elif (root / "fail-health-once").exists():
            (root / "fail-health-once").unlink()
            return 1
        elif args[-1] == "copy-web":
            first_check = root / "first-web-check"
            if first_check.exists():
                print(first_check.read_text())
                first_check.unlink()
            else:
                print(os.getenv("WEB_HEALTH", "true healthy"))
        elif (root / f"{args[-1]}.stopped").exists():
            print("false")
        else:
            (root / f"{args[-1]}.checked").touch()
            print(os.getenv("LIVE_HEALTH" if args[-1] == "copy-live" else "HEALTH", "true healthy"))
    elif args[:2] == ["network", "create"]:
        assert "--internal" in args
        (root / "network").write_text(args[args.index("--label") + 1])
        print("network")
    elif args[:2] == ["network", "ls"]:
        list_by_label(args, root, ("network", "other-network"))
    elif args[:2] == ["network", "rm"]:
        (root / args[-1]).unlink()
    elif args[0] == "run":
        if "--env-file" in args:
            env = Path(args[args.index("--env-file") + 1])
            assert stat.S_IMODE(env.stat().st_mode) == 0o600
            assert env.parent.stat().st_mode & 0o777 == 0o700
            values = dict(line.split("=", 1) for line in env.read_text().splitlines())
            assert "MultipleLines" not in values
            for role, target in (("workspace", "/cards"), ("projects", "/projects"), ("home", "/home")):
                assert f"type=bind,source={env.parent}/merged-{role},target={target}" in args
            assert args.count("--mount") == 5 and "--pull=never" in args
            if args[args.index("--network") + 1] == "none":
                assert values["Security__BootstrapCode"] == os.environ["CANARY"]
                assert values["Security__Profile"] == "networked"
            else:
                assert values["Security__Profile"] == "local" and values["AllowedHosts"] == "*"
                assert values["Security__PublicCloudflareEdge"] == "false"
                assert "Security__BootstrapCode" not in values
                assert not any("trustedproxy" in k.lower() for k in values)
            name = "copy-live" if args[-1].startswith("id-of-live-") and (root / "copy-api").exists() else "copy-api"
            if name == "copy-live":
                # Two versions must never write to the same copy.
                assert (root / "copy-api.stopped").exists()
                if os.getenv("FAIL_LIVE_RUN"):
                    return 1
            assert not (root / name).exists(), "Two API versions ran on one copy"
            assert args[args.index("--memory") + 1] == "12g"
            if args[args.index("--network") + 1] == "none":
                assert args[args.index("--cpus") + 1] == "6"
            (root / f"{name}.workspace").write_text(str(env.parent / "merged-workspace"))
        else:
            assert "container:copy-api" in args and "-p" not in args and "--publish" not in args
            if os.getenv("FAIL_WEB"):
                return 1
            caddy = Path(next(a.split(",")[1][7:] for a in args if a.startswith("type=bind")))
            assert "reverse_proxy 127.0.0.1:5031" in caddy.read_text()
            assert caddy.stat().st_mode & stat.S_IROTH
            name = "copy-web"
        (root / name).write_text(args[args.index("--label") + 1])
        print(name)
    elif args[0] == "rm":
        assert "-fv" in args
        if (root / "fail-rm-once").exists():
            (root / "fail-rm-once").unlink()
            return 1
        for name in args[2:]:
            (root / name).unlink()
            for left in root.glob(f"{name}.*"):
                left.unlink()
        if os.getenv("SLOW_RM"):
            (root / "removing").touch()
            time.sleep(1)
    elif args[0] == "stop":
        assert args[1:3] == ["-t", "30"] and (root / args[-1]).exists()
        if os.getenv("FAIL_STOP"):
            return 1
        (root / f"{args[-1]}.stopped").touch()
    elif args[0] == "exec":
        assert args[1:] == ["-i", args[2], "curl", "--silent", "--config", "-"]
        answer, status = record_api(root, args[2], sys.stdin.read())
        print(json.dumps(answer), status, sep="\n", end="")
    elif args[0] == "logs":
        print("startup-phase", os.environ["CANARY"])
        projects = os.getenv("LIVE_PROJECTS", "7") if args[-1] == "copy-live" else "7"
        print(f"registry-bootstrap-complete workspaces=2 projectsDiscovered=0 projectsTotal={projects} skipped=0")
    elif args[0] == "stats":
        print("32MiB cpu=0.1%")
    else:
        raise AssertionError((program, args))
    return 0


def layout(root):
    for name in ("bin", "stack", "source workspace", "project-data", "local-home"):
        (root / name).mkdir()
    volumes = []
    for target, source in [("/cards", "source workspace"), ("/projects", "project-data"), ("/home", "local-home"),
                           ("/keys/kek", "test.key"), ("/app/appsettings.Local.json", "settings.json")]:
        file = target in ("/keys/kek", "/app/appsettings.Local.json")
        if file:
            (root / source).touch()
        volumes.append(dict(type="bind", source=str(root / source), target=target, read_only=file))
    security = root / "source workspace/.security"
    security.mkdir()
    (security / "access-state.json").write_text(json.dumps({"Users": ["owner"]}))
    config = {"services": {
        "backend-fixture": {"image": "example.invalid:5050/release/api@sha256:" + "f"*64, "volumes": volumes,
                            "environment": {"TaskRepository": "/cards", "HOME": "/home", "Secrets__KeyFile": "/keys/kek",
                                            "Backup__Sources__projects__Path": "/projects",
                                            "Security__BootstrapCode": os.environ["CANARY"],
                                            "STUDIO_DOMAIN": "studio.test",
                                            "Security__Profile": "networked", "Security__PublicCloudflareEdge": "true",
                                            "Security__TrustedProxyAddresses__1": "192.0.2.1",
                                            "MultipleLines": "first\nsecond"}},
        "site-fixture": {"image": "example.invalid:5050/site:old", "depends_on": {"backend-fixture": {}},
                         "volumes": [{"target": "/etc/caddy/Caddyfile"}]}}}
    (root / "compose.json").write_text(json.dumps(config))
    for name in FAKES:
        (root / "bin" / name).symlink_to(Path(__file__).resolve())


def call(*args, code=0, **env):
    result = subprocess.run(args, capture_output=True, text=True, timeout=120, env={**os.environ, **env})
    output = result.stdout + result.stderr
    assert os.environ["CANARY"] not in output
    assert result.returncode == code, (args, code, result.returncode, output)
    return result.stdout


def pinned_preflight():
    pinned = "sha256:" + "f" * 64
    out = call(TOOLS / "preflight-start.sh", pinned, "0", HEALTH="true healthy")
    assert f"@{pinned}, deadline" in out
    assert out.splitlines()[-1].startswith("result=healthy seconds=")


def environment(root):
    return dict(FIXTURE=str(root), STUDIO_STACK_DIR=str(root / "stack"), STUDIO_COPY_STATE_DIR=str(root / "state"),
                PATH=str(root / "bin") + os.pathsep + os.environ["PATH"])


def left_over(root):
    return [*(root / "state").glob("*/run-*"), *(root / name for name in CONTAINERS[:3] if (root / name).exists())]


def live_data(root):
    return {str(path.relative_to(root)): path.is_file() and path.read_bytes()
            for name in ("source workspace", "project-data", "local-home") for path in (root / name).rglob("*")}


def together(*cases):
    """Run cases that have their own fixtures. Most of their time is the start of small processes."""
    with ThreadPoolExecutor(4) as pool:
        for done in [pool.submit(case) for case in cases]:
            done.result()


def reverse_starts(base):
    """The live version starts on the copy that the candidate has written to."""
    def outcome(name, code=0, state=None, **env):
        root = base / name.replace(" ", "-")
        root.mkdir()
        layout(root)
        (root / "index-warming").touch()
        if state is not None:
            path = root / "source workspace/.security/access-state.json"
            path.write_text(state) if state else path.unlink()
        before = live_data(root)
        lines = call(TOOLS / "preflight-start.sh", "candidate", "0", code=code, **environment(root), **env).splitlines()
        assert not left_over(root), (name, left_over(root))
        assert live_data(root) == before, name
        calls = [json.loads(line) for line in (root / "calls").read_text().splitlines()]
        images = [call[-1] for call in calls if call[:2] == ["docker", "run"]]
        return lines, next((line for line in lines if line.startswith("reverse-start=")), None), images

    def both_fine():
        lines, reverse, images = outcome("both fine")
        assert reverse == "reverse-start=healthy seconds=0", lines
        assert "Live data is mounted as the read-only layer of the copy" in lines
        assert lines[-1].startswith("result=healthy seconds=")
        assert images == ["example.invalid:5050/release/api:candidate", "id-of-live-backend-fixture"]
        assert not (base / "both-fine/index-warming").exists()

    def candidate_fails():
        # The live version is not started and nothing is said about the way back.
        lines, reverse, images = outcome("candidate fails", code=1, HEALTH="false starting")
        assert reverse is None and lines[-1].startswith("result=exited") and len(images) == 1, lines

    def wrong_mount():
        # A mount that could write to the live data stops before the first container.
        assert outcome("wrong mount", code=3, WRONG_MOUNT="merged-projects")[1:] == (None, [])

    def no_way_back(expected, name, **env):
        # The candidate itself is fine, so the preflight still succeeds.
        lines, reverse, _ = outcome(name, **env)
        assert reverse == f"reverse-start={expected} seconds=0", (name, lines)
        assert lines[-1].startswith("result=healthy seconds="), (name, lines)

    cases = [both_fine, candidate_fails, wrong_mount]
    cases += [partial(no_way_back, expected, name, **env) for expected, name, env in (
        ("exited", "live exits", {"LIVE_HEALTH": "false starting"}),
        ("unhealthy", "live hangs", {"LIVE_HEALTH": "true starting"}),
        ("unreadable", "live loses the prompt", {"LOSE_PROMPT": "1"}),
        ("unreadable", "live reads fewer projects", {"LIVE_PROJECTS": "0"}),
        ("unreadable", "live refuses the card", {"FAIL_REQUEST": "copy-live GET 500"}),
        ("not-written", "candidate refuses the change", {"FAIL_REQUEST": "copy-api PUT 500"}),
        ("not-written", "candidate refuses the card", {"FAIL_REQUEST": "copy-api POST 403"}),
        ("not-started", "candidate does not stop", {"FAIL_STOP": "1"}),
        ("not-started", "live does not run", {"FAIL_LIVE_RUN": "1"}),
        ("not-started", "no live version", {"NO_LIVE": "1"}),
        ("not-started", "no access state", {"state": ""}),
        ("not-started", "damaged access state", {"state": "{"}),
        ("not-started", "access state of another shape", {"state": "[]"}))]
    together(*cases)


def stops(base):
    """A stop in the middle leaves no copy and no container, also when the signal arrives twice."""
    def wait_for(path, process):
        end = time.monotonic() + 60
        while not path.exists():
            assert process.poll() is None and time.monotonic() < end, (path.name, process.communicate())
            time.sleep(0.02)

    def stopped(marker, signum, env):
        root = base / f"{marker}-{signum}"
        root.mkdir()
        layout(root)
        process = subprocess.Popen([TOOLS / "preflight-start.sh", "candidate"], stdout=subprocess.PIPE,
                                   stderr=subprocess.STDOUT, text=True,
                                   env={**os.environ, **environment(root), "SLOW_RM": "1", **env})
        wait_for(root / marker, process)
        process.send_signal(signum)
        # A stopped unit signals the tool directly and through sudo. The second one meets the cleanup.
        wait_for(root / "removing", process)
        process.send_signal(signum)
        output, _ = process.communicate(timeout=60)
        assert not left_over(root), (marker, output)
        assert os.environ["CANARY"] not in output
        # Only a preflight that was already complete can still report success.
        assert process.returncode == (0 if marker == "removing" else 3), (marker, output)

    def killed():
        # A killed preflight cannot clean up. The next one removes its running container and its copy.
        root = base / "killed"
        root.mkdir()
        layout(root)
        call(TOOLS / "preflight-start.sh", "candidate", "0", HEALTH="false", code=1, **environment(root))
        (next((root / "state").glob("preflight-*")) / "run-killed").mkdir()
        (root / "copy-api").write_text("studio.operator-copy=run-killed")
        call(TOOLS / "preflight-start.sh", "candidate", "0", HEALTH="false", code=1, **environment(root))
        assert not left_over(root)

    together(killed, *(partial(stopped, marker, signum, env) for signum in (signal.SIGTERM, signal.SIGINT)
                       for marker, env in (("copy-api.checked", {"HEALTH": "true starting"}),
                                           ("copy-live.checked", {"LIVE_HEALTH": "true starting"}), ("removing", {}))))


def isolated(root, *needles):
    """Foreign containers stay, only the expected images and mounts are used, and no secret is recorded."""
    assert not left_over(root)
    for name in ("other-api", "other-network"):
        assert (root / name).read_text() == "studio.operator-copy=run-other"
    trace = (root / "calls").read_text()
    for needle in ("example.invalid:5050/release/api:candidate", "id-of-live-backend-fixture", "target=/keys/kek,readonly",
                   "target=/app/appsettings.Local.json,readonly", "target=/cards",
                   "lowerdir=" + str(root / "source workspace"), *needles):
        assert needle in trace, needle
    assert os.environ["CANARY"] not in trace
    assert not any(os.environ["CANARY"] in log.read_text() for log in (root / "state").rglob("*.log"))


def way_back(root):
    """With --then-live a live version that does not pass on the same copy fails the preflight."""
    preflight = TOOLS / "preflight-start.sh"

    def attempt(code, last, **env):
        (root / "calls").unlink(missing_ok=True)
        out = call(preflight, "candidate", "0", "--then-live", code=code, **env)
        assert out.splitlines()[-1].startswith(f"result={last} seconds="), out
        assert not left_over(root)
        return out, [json.loads(line) for line in (root / "calls").read_text().splitlines()]

    out, calls = attempt(0, "healthy")
    assert "reverse=healthy" in out and "reverse-start=healthy" in out
    mounts = [args for program, *args in calls if program == "mount"]
    assert len(mounts) == 3, "The second start must use the same copy"
    steps = [args for program, *args in calls if program == "docker" and args[0] in ("run", "stop", "rm")]
    assert [args[0] for args in steps] == ["run", "stop", "run", "rm"], steps
    assert steps[0][-1].endswith("/release/api:candidate") and steps[2][-1] == "id-of-live-backend-fixture"
    # Apart from the image both starts are the same, including the limits and the mounts.
    assert steps[0][:-1] == steps[2][:-1]
    for env in ({"LIVE_HEALTH": "false"}, {"LIVE_HEALTH": "true starting"}, {"LIVE_PROJECTS": "0"},
                {"LOSE_PROMPT": "1"}, {"FAIL_REQUEST": "copy-api PUT 500"}, {"FAIL_STOP": "1"}):
        assert "reverse=no-way-back" in attempt(1, "no-way-back", **env)[0]
    # A failed new version ends the trial, and the live version does not start.
    out, calls = attempt(1, "exited", HEALTH="false")
    assert "reverse" not in out and not any("id-of-live-backend-fixture" in args[-1:] and "run" in args for args in calls)
    call(preflight, "candidate", "0", "--then-live", NO_LIVE="1", code=2)
    call(preflight, "candidate", "0", "--other", code=2)


def preflights(root):
    preflight = TOOLS / "preflight-start.sh"
    for name in ("other-api", "other-network"):
        (root / name).write_text("studio.operator-copy=run-other")
    for script in (preflight, TOOLS / "shadow-studio.sh", TOOLS / "prune-prep-runs.sh"):
        assert "Usage:" in call(script, "--help")
    for state, code, result in [("true healthy", 0, "healthy"), ("false starting", 1, "exited"),
                                ("true starting", 1, "unhealthy"), ("true", 1, "unhealthy")]:
        out = call(preflight, "candidate", "0", HEALTH=state, code=code)
        assert out.splitlines()[-1].startswith(f"result={result} seconds=")
        assert "startup-phase [redacted]" in out
    pinned_preflight()
    (root / "fail-health-once").touch()
    assert call(preflight, "candidate", "0", code=1).splitlines()[-1].startswith("result=unhealthy seconds=")
    call(preflight, "candidate", MISSING_IMAGE="1", code=2)
    call(preflight, "candidate", FAIL_MOUNT="merged-projects", BUSY="1", code=3)
    assert list((root / "state").glob("*/run-*/merged-workspace/mounted"))
    call(preflight, "candidate", FAIL_MOUNT="merged-projects", code=3)
    isolated(root)


def shadows(root):
    shadow = TOOLS / "shadow-studio.sh"
    for name in ("other-api", "other-network"):
        (root / name).write_text("studio.operator-copy=run-other")
    call(shadow, "start", FREE_PERCENT="14", code=2)
    call(shadow, "start", NO_WATCHDOG="1", code=3)
    call(shadow, "start", FAIL_WEB="1", code=3)
    (root / "first-web-check").write_text("true unhealthy")
    call(shadow, "start", WEB_HEALTH="false", code=1)
    assert not any((root / n).exists() for n in ("copy-api", "copy-web", "network"))
    (root / "fail-health-once").touch()
    call(shadow, "start", WEB_HEALTH="true", FREE_PERCENT="15")
    assert "api=healthy web=running" in call(shadow, "status", WEB_HEALTH="true")
    old_watch = json.loads((root / "watch").read_text())
    assert "limit_bytes=4294967296" in call(shadow, "status")
    assert "lifetime_seconds=1800" in call(shadow)
    assert not list((root / "state").rglob("api.env"))
    call(shadow, "start", code=2)
    (root / "fail-rm-once").touch()
    call(shadow, "stop")
    assert not any((root / n).exists() for n in ("copy-api", "copy-web", "network", "fail-rm-once"))
    call(shadow, "start", "candidate", STUDIO_SHADOW_LIMIT_MIB="1")
    call(*old_watch)
    # A missed size sample and a missed health check precede the confirmed exit.
    (root / "fail-size-once").touch()
    (root / "fail-health-once").touch()
    (root / "first-web-check").write_text("false")
    watchdog_output = call(*json.loads((root / "watch").read_text()))
    assert "container exited" in watchdog_output, watchdog_output
    assert not (root / "first-web-check").exists()
    (root / "fail-size-once").touch()
    (root / "fail-address-once").touch()
    assert "address 192.0.2.10:8080" in call(shadow, "start", "candidate", STUDIO_SHADOW_LIMIT_MIB="1")
    run, = (root / "state").glob("shadow-*/run-*")
    with (run / "upper-home" / "growth").open("wb") as fd:
        fd.write(bytes(1024**2))
    assert "write limit reached" in call(*json.loads((root / "watch").read_text()))
    call(shadow, "start", STUDIO_SHADOW_LIFETIME_SECONDS="600")
    receipt, = (root / "state").glob("shadow-*/run-*/session.json")
    session = json.loads(receipt.read_text())
    assert session["lifetime"] == 600
    session["start"] -= 600
    receipt.write_text(json.dumps(session))
    assert "lifetime reached" in call(*json.loads((root / "watch").read_text()))
    call(shadow, "start")
    assert "could not read shadow state or usage" in call(*json.loads((root / "watch").read_text()), FAIL_SIZE="1")
    assert "stopped" in call(shadow)
    call(shadow, "start", ROOTFS_BYTES=str(4096 * 1024**2), code=1)
    assert "stopped" in call(shadow)
    assert not any((root / n).exists() for n in ("copy-api", "copy-web", "network"))
    isolated(root, "example.invalid:5050/site:candidate", "id-of-live-site-fixture")


def prune(root):
    tool = TOOLS / "prune-prep-runs.sh"
    work = root / "runner work"
    runs = work / "proj" / "caches" / "preparation" / ".runs"
    runs.mkdir(parents=True)
    environ = root / "proc" / "123" / "environ"
    environ.parent.mkdir(parents=True)
    opts = dict(RUNNER_WORKDIR=str(work), STUDIO_PROC_ROOT=str(root / "proc"))
    old, active, fresh, link = [k * 32 for k in "abcd"]
    for name in (old, active, fresh, "other name"):
        (runs / name).mkdir()
        if name != fresh:
            os.utime(runs / name, (1, 1))
    (runs / link).symlink_to(root / "source workspace")
    environ.write_bytes(f"x=y\0CACHE=/container/preparation/.runs/{active}/packages\0".encode())
    assert "removed=1 left=4" in call(tool, "proj", **opts)
    assert {p.name for p in runs.iterdir()} == {active, fresh, link, "other name"}
    environ.unlink()
    environ.mkdir()  # Unreadable environment, even when the test runs as root.
    call(tool, "proj", code=1, **opts)
    assert (runs / active).is_dir()
    (work / "alias").symlink_to(work / "proj")
    call(tool, "alias", code=1, **opts)
    call(tool, "../proj", code=2, **opts)
    call(tool, "absent", **opts)


PARTS = {part.__name__: part for part in (preflights, reverse_starts, way_back, stops, shadows, prune)}


def main():
    names = sys.argv[1:] or list(PARTS)
    if len(names) > 1:
        runs = [subprocess.Popen([sys.executable, "-B", __file__, name]) for name in names]
        failed = [name for name, run in zip(names, runs, strict=True) if run.wait()]
        if failed:
            sys.exit(f"FAIL: {', '.join(failed)}")
        print("Not exercised: real overlayfs, Docker image boot and networking, systemd scheduling, SSH/browser access or host PID visibility.")
        return
    with tempfile.TemporaryDirectory(prefix="studio-host-tools-") as tmp:
        root = Path(tmp)
        os.environ.update(CANARY=os.urandom(16).hex(), **environment(root))
        layout(root)
        PARTS[names[0]](root)
    print(f"PASS: {names[0]}", flush=True)


if __name__ == "__main__":
    name = Path(sys.argv[0]).name
    if name in FAKES:
        sys.exit(fake(name, sys.argv[1:], Path(os.environ["FIXTURE"])))
    main()
