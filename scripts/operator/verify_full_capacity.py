"""Reserve a private cgroup v2 subtree for one operator verification trial."""

from contextlib import ExitStack
import os
from pathlib import Path
import select
import subprocess
import tempfile
import time


CGROUP_ROOT = Path("/sys/fs/cgroup")


def counters(path):
    return {key: int(value) for key, value in (line.split() for line in path.read_text().splitlines())}


def check_effective_cpus(root):
    parents = [parent for parent in root.parents if parent.is_relative_to(CGROUP_ROOT)]
    for parent in parents:
        try:
            quota, period = (parent / "cpu.max").read_text().split()
        except FileNotFoundError:
            # The cgroup v2 hierarchy root has no CPU quota file.
            if parent == CGROUP_ROOT:
                continue
            raise
        if quota != "max" and int(quota) < 2 * int(period):
            raise ValueError(f"Ancestor {parent} has a CPU quota below two CPUs.")

    for group in (root, *parents):
        try:
            cpus = (group / "cpuset.cpus.effective").read_text().strip()
        except FileNotFoundError:
            # A subtree without the cpuset controller inherits the nearest effective set.
            continue
        count = 0
        if cpus:
            for entry in cpus.split(","):
                first, _, last = entry.partition("-")
                count += int(last or first) - int(first) + 1
        if count < 2:
            raise ValueError(f"Cgroup {group} has fewer than two CPUs in its effective CPU set.")
        return
    raise ValueError("The effective CPU set could not be determined.")


class Capacity:
    def __init__(self, root):
        self.cleanup = ExitStack()
        self.groups = {}
        root = root.resolve()
        if not root.is_relative_to(CGROUP_ROOT) or root == CGROUP_ROOT:
            raise ValueError("Capacity root must be a dedicated cgroup v2 below /sys/fs/cgroup.")
        quota, period = (root / "cpu.max").read_text().split()
        memory = (root / "memory.max").read_text().strip()
        if quota == "max" or int(quota) < 2 * int(period) or memory == "max":
            raise ValueError("Capacity root must reserve at least two CPUs and have a finite memory limit.")
        check_effective_cpus(root)
        if counters(root / "cgroup.events").get("populated", 1):
            raise ValueError("Capacity root already contains running processes.")
        workers = int(quota) // (2 * int(period))
        self.limits = {
            "root": str(root), "cpuMax": f"{quota} {period}", "memoryMaxBytes": int(memory),
            "laneCpuMax": f"{int(quota) // 2} {period}", "laneMemoryMaxBytes": int(memory) // 2,
        }
        try:
            self.group = Path(tempfile.mkdtemp(prefix="verify-full-", dir=root))
            self.cleanup.callback(self.group.rmdir)
            (self.group / "cgroup.subtree_control").write_text("+cpu +memory")
            for lane in ("build", "frontend", "dotnet"):
                group = self.group / lane
                group.mkdir()
                self.cleanup.callback(group.rmdir)
                self.groups[lane] = group
                if lane != "build":
                    (group / "cpu.max").write_text(self.limits["laneCpuMax"])
                    (group / "memory.max").write_text(str(self.limits["laneMemoryMaxBytes"]))
                # Check that this process can actually move a child into each reserved group.
                subprocess.run(self.command(lane, ["true"]), check=True, capture_output=True, timeout=5)
            self.memory()
            if not all(os.access(group / "cgroup.kill", os.W_OK) for group in (self.group, *self.groups.values())):
                raise PermissionError("Reserved groups must allow interrupted commands to be killed.")
        except BaseException:
            try:
                self.close()
            except OSError as cleanup_error:
                raise RuntimeError(f"Capacity setup could not be cleaned up: {cleanup_error}") from cleanup_error
            raise
        self.workers = str(workers)

    def command(self, lane, command):
        return ["sh", "-c", 'echo "$$" > "$1/cgroup.procs" || exit 125; shift; exec "$@"',
                "verify-full-capacity", str(self.groups[lane]), *command]

    def memory(self):
        return {
            "source": "cgroup-v2-memory.peak",
            "bytes": int((self.group / "memory.peak").read_text()),
            "lanes": {lane: int((group / "memory.peak").read_text()) for lane, group in self.groups.items()},
            "events": counters(self.group / "memory.events"),
        }

    def kill(self, lane):
        (self.groups[lane] / "cgroup.kill").write_text("1")

    def populated(self):
        return counters(self.group / "cgroup.events").get("populated", 1) == 1

    def close(self):
        with self.cleanup:
            if self.groups and self.populated():
                (self.group / "cgroup.kill").write_text("1")
                # Wait for the kernel's populated transition before removing the subtree.
                with (self.group / "cgroup.events").open() as events:
                    poller = select.poll()
                    poller.register(events, select.POLLPRI | select.POLLERR)
                    events.read()
                    deadline = time.monotonic() + 5
                    while self.populated() and time.monotonic() < deadline:
                        poller.poll(max(0, int((deadline - time.monotonic()) * 1000)))
                        events.seek(0)
                        events.read()
