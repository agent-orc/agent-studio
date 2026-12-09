"""Exercise serving handover against two isolated copies of the built API on Linux."""

import base64
import hashlib
import json
import os
from pathlib import Path
import secrets
import shutil
import signal
import subprocess
import sys
import tempfile
import time
import urllib.request


DOTNET = shutil.which("dotnet")
PORT_ALLOCATOR = Path(__file__).resolve().parents[3] / "scripts" / "find-free-port.mjs"


def release_copy(assembly, directory, sha):
    shutil.copytree(assembly.parent, directory)
    marker = directory / "RELEASE-SHA"
    marker.unlink(missing_ok=True)
    marker.write_text(sha + "\n")
    return directory / assembly.name


def hashes(directory):
    return {path.relative_to(directory): hashlib.sha256(path.read_bytes()).hexdigest()
            for path in directory.rglob("*") if path.is_file()}


def probe(assembly, workspace, state, success):
    result = subprocess.run([DOTNET, assembly, "--verify-serving-generation", workspace, state],
                            capture_output=True, text=True, timeout=90)
    assert (result.returncode == 0) == success, (result.stdout, result.stderr)
    return json.loads(result.stdout) if success else result.stderr


def start(assembly, workspace, state, generation, key, log):
    port = int(subprocess.check_output(["node", PORT_ALLOCATOR], text=True))
    env = {"PATH": "/usr/bin:/bin", "HOME": str(state), "ASPNETCORE_ENVIRONMENT": "Testing",
           "AGENT_STUDIO_LOCAL_STATE_ROOT": str(state),
           "AGENT_STUDIO_SECRETS_KEK": key,
           "DOTNET_PROCESSOR_COUNT": os.environ.get("DOTNET_PROCESSOR_COUNT", "2"),
           "DOTNET_EnableDiagnostics": "0",
           "Logging__BackendFile__LogDirectory": str(state / "logs"),
           "Security__Profile": "networked", "CodexModels__WarmupOnBoot": "false",
           "TaskRepository": str(workspace), "ServingGeneration__Requested": str(generation)}
    with log.open("w") as output:
        api = subprocess.Popen([DOTNET, assembly, "--urls", f"http://127.0.0.1:{port}"],
                               cwd=assembly.parent, env=env, stdout=output, stderr=subprocess.STDOUT)
    return api, f"http://127.0.0.1:{port}/healthz/container"


def ready(process, url, generation, log):
    deadline = time.monotonic() + 180
    last_error = None
    while time.monotonic() < deadline and process.poll() is None:
        try:
            with urllib.request.urlopen(url, timeout=1) as response:
                assert response.headers["X-Agent-Studio-Serving-Generation"] == str(generation)
                return
        except OSError as error:
            last_error = error
            time.sleep(0.5)
    raise AssertionError(f"writer {generation} did not start ({last_error})\n{log.read_text()[-5000:]}")


def main(assembly):
    with tempfile.TemporaryDirectory(prefix="studio-serving-process-") as tmp:
        scratch = Path(tmp)
        first = release_copy(assembly, scratch / "first", "a" * 40)
        next_release = release_copy(assembly, scratch / "next", "b" * 40)
        workspace, state = scratch / "workspace", scratch / "state"
        workspace.mkdir()
        state.mkdir()
        key = base64.b64encode(secrets.token_bytes(32)).decode("ascii")
        processes = []

        def launch(release, generation):
            log = scratch / f"launch-{len(processes)}.log"
            process, url = start(release, workspace, state, generation, key, log)
            processes.append(process)
            return process, url, log

        def reject(release, generation, error):
            process, _, log = launch(release, generation)
            assert process.wait(timeout=90) != 0
            assert error in log.read_text(), log.read_text()[-3000:]

        try:
            first_process, url, log = launch(first, 1)
            ready(first_process, url, 1, log)
            first_process.send_signal(signal.SIGSTOP)
            before = hashes(workspace)
            proof = probe(next_release, workspace, state, success=True)
            assert proof["nextGeneration"] == 2, proof
            assert before == hashes(workspace), "candidate changed workspace state"
            reject(next_release, 2, "writer.lock")
            print("Partitioned generation 1 retained custody while the candidate verified read-only.")

            first_process.kill()
            first_process.wait(timeout=90)
            attempt = workspace / ".metadata" / "attempt-authority.json"
            attempt.parent.mkdir(exist_ok=True)
            previous = attempt.read_bytes() if attempt.exists() else None
            attempt.write_text('{"schemaVersion":999}')
            assert "schema 999" in probe(next_release, workspace, state, success=False)
            reject(next_release, 2, "schema 999")
            if previous is None:
                attempt.unlink()
            else:
                attempt.write_bytes(previous)

            restarted, url, log = launch(first, 1)
            ready(restarted, url, 1, log)
            restarted.terminate()
            restarted.wait(timeout=90)
            second_process, url, log = launch(next_release, 2)
            ready(second_process, url, 2, log)
            reject(first, 1, "writer.lock")
            second_process.kill()
            second_process.wait(timeout=90)
            reject(first, 1, "requested serving generation is stale")
            print("Generation 1 was refused both with and without a live generation 2.")

            restarted, url, log = launch(next_release, 2)
            ready(restarted, url, 2, log)
            assert probe(first, workspace, state, success=True)["nextGeneration"] == 3
            restarted.terminate()
            restarted.wait(timeout=90)
            rolled_back, url, log = launch(first, 3)
            ready(rolled_back, url, 3, log)
            print("Generation 2 restarted in place. The compatible earlier release took generation 3.")
        finally:
            for process in processes:
                if process.poll() is None:
                    process.kill()
                process.wait(timeout=90)


if __name__ == "__main__":
    if DOTNET is None:
        sys.exit("The serving generation drill requires dotnet on PATH.")
    main(Path(sys.argv[1]).resolve())
