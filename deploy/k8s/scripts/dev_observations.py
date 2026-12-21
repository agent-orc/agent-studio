"""Shared KORI DEV API and read-only fleet observations."""

import json
import os
from pathlib import Path
import stat
import subprocess
import time
from urllib import error, parse, request

from deploy_tools import ScriptError
import rehearsal_receipts as proof

ORIGIN = "https://studio-dev.kori.internal"
NAMESPACE = "studio-dev"
WORKLOAD_IMAGES = {"api": "api", "frontend": "web", "operations-server": "operations-server",
                   "operations-agent": "operations-agent", "runner-coding": "runner", "runner-review": "runner"}


class NoRedirect(request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


class ApiFailure(ScriptError):
    def __init__(self, path, status):
        super().__init__(f"DEV {path.split('?')[0]} returned HTTP {status}")
        self.status = status


def read_owner_token(token_file, name):
    with Path(token_file).open() as token:
        info = os.fstat(token.fileno())
        proof.require(stat.S_ISREG(info.st_mode) and info.st_uid == os.geteuid() and not info.st_mode & 0o077,
                      f"{name} token must be in an owner-only file")
        value = token.read().strip()
    proof.require(bool(value), f"{name} token is empty")
    return value


class DevApi:
    def __init__(self, token_file):
        self.token = read_owner_token(token_file, "DEV")
        self.opener = request.build_opener(request.ProxyHandler({}), NoRedirect())

    def send(self, path, body=None):
        proof.require(path.startswith("/api/") or path == "/healthz", "invalid DEV API route")
        headers = {"Authorization": "Bearer " + self.token, "X-Client-Id": "local-default"}
        data = None
        if body is not None:
            headers["Content-Type"] = "application/json"
            data = json.dumps(body).encode()
        try:
            with self.opener.open(request.Request(ORIGIN + path, data, headers), timeout=30) as response:
                return response.status, response.headers, json.load(response)
        except error.HTTPError as failure:
            raise ApiFailure(path, failure.code) from None
        except (OSError, ValueError):
            raise ScriptError(f"DEV {path.split('?')[0]} unavailable or invalid response") from None

    def get(self, path):
        return self.send(path)[2]

    def post(self, path, body):
        return self.send(path, body)[2]

    def find_task(self, project_id, task_id):
        try:
            status, _, body = self.send(task_path(project_id, task_id))
            proof.require(status == 200 and isinstance(body.get("info"), dict), "task detail is not ready")
            return body["info"]
        except ApiFailure as failure:
            if failure.status != 404:
                raise
            return None


def check_health(api, sample_id):
    started = time.monotonic()
    try:
        status, headers, _ = api.send("/healthz")
        version = api.get("/api/system/version")
        proof.require(version.get("dirty") is False and version.get("legacy") is False,
                      "DEV API has no released build identity")
        # The frontend proxy may strip health headers. The version endpoint
        # reports the immutable manifest captured at process startup.
        proof.require(headers.get("X-Agent-Studio-Commit", version["commit"]) == version["commit"]
                      and headers.get("X-Agent-Studio-Tag", version["tag"]) == version["tag"],
                      "DEV health and version identities disagree")
        return {"id": sample_id, "at": proof.now(), "status": status,
                "commit": version["commit"], "releaseId": version["tag"],
                "milliseconds": round((time.monotonic() - started) * 1000)}
    except (ScriptError, KeyError, TypeError):
        return {"id": sample_id, "at": proof.now(), "status": 0, "commit": None, "releaseId": None,
                "milliseconds": round((time.monotonic() - started) * 1000)}


def fleet(configuration):
    # Read only. The operator supplies a context with namespace-scoped pod read permission.
    command = ["kubectl", "--context", configuration["kubeContext"], "-n", NAMESPACE, "get", "pods", "-o", "json", "--request-timeout=20s"]
    result = subprocess.run(command, capture_output=True, text=True, timeout=30, check=True)
    rows = []
    for pod in json.loads(result.stdout)["items"]:
        workload = pod["metadata"].get("labels", {}).get("app.kubernetes.io/name")
        if workload not in WORKLOAD_IMAGES:
            continue
        statuses = {row["name"]: row for row in pod.get("status", {}).get("containerStatuses", [])}
        name = "runner" if workload.startswith("runner-") else workload
        container = next(row for row in pod["spec"]["containers"] if row["name"] == name)
        status = statuses.get(name, {})
        rows.append({"workload": workload, "imageKey": WORKLOAD_IMAGES[workload], "uid": pod["metadata"]["uid"],
                     "image": container["image"], "imageId": status.get("imageID", ""),
                     "ready": status.get("ready", False), "terminating": bool(pod["metadata"].get("deletionTimestamp"))})
    return rows


def task_path(project_id, task_id=None):
    suffix = "/" + parse.quote(task_id, safe="") if task_id else "/"
    return "/api/tasks" + suffix + "?" + parse.urlencode({"project": project_id})


