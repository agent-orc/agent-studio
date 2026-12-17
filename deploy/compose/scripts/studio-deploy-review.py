"""Small file operations sent over SSH to the review host."""

from datetime import datetime, timezone
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import uuid


def quarantine(root):
    root = root.resolve(strict=True)
    age_limit = time.time() - 6 * 3600
    aside = root.with_name(root.name + "-deploy-stale")
    for work in sorted(root.iterdir()):
        if work.name.startswith(".") or work.is_symlink() or not work.is_dir():
            continue
        if work.stat().st_mtime >= age_limit:
            continue
        # The review client is drained and the caller has checked its worker
        # processes. Check references from the host too, including other clients.
        used = subprocess.run(["sudo", "-n", "lsof", "-nP", "+D", work],
                              capture_output=True, timeout=30)
        if used.returncode == 0:
            continue
        if used.returncode != 1 or used.stdout or used.stderr:
            raise RuntimeError(f"cannot establish whether {work} is in use")
        aside.mkdir(mode=0o700, exist_ok=True)
        stamp = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ")
        work.rename(aside / f"{work.name}-{stamp}-{uuid.uuid4().hex[:8]}")


def save_image(env_file, image):
    # The review Compose stack takes its persistent desired image from .env.
    with tempfile.TemporaryDirectory(dir=env_file.parent) as scratch:
        staged = Path(scratch) / ".env"
        entries = env_file.read_text().splitlines()
        entries = [line for line in entries if line.partition("=")[0].strip() != "REVIEW_IMAGE_REF"]
        with staged.open("w") as stream:
            os.fchmod(stream.fileno(), env_file.stat().st_mode & 0o777)
            stream.write("\n".join([*entries, f"REVIEW_IMAGE_REF={image}"]) + "\n")
            stream.flush()
            os.fsync(stream.fileno())
        staged.replace(env_file)


if sys.argv[1] == "quarantine":
    quarantine(Path(sys.argv[2]))
elif sys.argv[1] == "image":
    save_image(Path(sys.argv[2]), sys.argv[3])
else:
    sys.exit("unknown review file operation")
