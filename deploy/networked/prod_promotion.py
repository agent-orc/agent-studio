"""Approval and evidence adapter for the existing PROD server-first deploy."""

import datetime as dt
import json
from pathlib import Path
import subprocess
import sys
from urllib import request, error, parse

from deploy_proof import DeployError, private_json, require, hex_value

DEV_SCRIPTS = Path(__file__).resolve().parents[1] / "k8s" / "scripts"
sys.path.insert(0, str(DEV_SCRIPTS))
import promotion_soak
import rehearsal_receipts as proof
from dev_observations import NoRedirect, read_owner_token


def configured(manifest):
    config = manifest.get("prodPromotion")
    target = manifest.get("targetEnvironment")
    if isinstance(target, str) and target.lower() in ("prod", "agt-prod", "production") and not config:
        raise DeployError("PROD requires the exact DEV promotion gate")
    if config is not None:
        if (manifest.get("targetEnvironment") != "agt-prod" or not isinstance(config, dict)
                or not manifest.get("artifactRegistry") or manifest.get("workerRollout")):
            raise DeployError("promotion gate is bound to the agt-prod target")
        origin = parse.urlsplit(config["origin"])
        if (origin.scheme != "https" or not origin.hostname or origin.hostname == "studio-dev.kori.internal"
                or origin.username or origin.password or origin.path or origin.query or origin.fragment):
            raise DeployError("promotion authority must use the exact PROD HTTPS origin")
    return config


def qualify(config, state, plan, plan_digest, now):
    """G1-G4, from the controller journal and the exact private PROD plan."""
    try:
        evidence = promotion_soak.qualify(Path(config["devJournal"]), now)
        readiness, readiness_digest = private_json(config["readinessFile"])
        require(readiness, "environment", "agt-prod")
        require(readiness, "planSha256", plan_digest)
        require(readiness, "manifestSha256", state["manifestSha256"])
        require(readiness, "releaseId", evidence["releaseId"])
        require(readiness, "commit", evidence["commit"])
        require(readiness, "digests", evidence["digests"])
        checked = proof.instant(readiness["checkedAt"])
        if not now - dt.timedelta(hours=2) <= checked <= now:
            raise DeployError("PROD recovery readiness is stale")
        for key in ("targetApproved", "settingsPinned", "retainedImages", "retainedArchives",
                    "backupVerified", "restoreVerified", "quietPoint", "admissionChecked"):
            if readiness.get(key) is not True:
                raise DeployError(f"PROD readiness requires {key}=true")
        if not readiness.get("backupId") or not hex_value(readiness.get("settingsSha256"), 64):
            raise DeployError("verified backup and separately pinned PROD settings required")
        snapshots = plan["operatorRequest"]["liveIdentities"]
        if sum(row.get("environmentSettingsSha256") == readiness["settingsSha256"] for row in snapshots.values()) != 1:
            raise DeployError("PROD settings differ from the approved live snapshot")
        if type(readiness["schemaCompatible"]) is not bool or type(readiness["rollbackApproved"]) is not bool:
            raise DeployError("explicit schema compatibility and rollback scope required")
        if readiness["rollbackApproved"] and not readiness["schemaCompatible"]:
            raise DeployError("incompatible downgrade requires maintenance recovery")
        require(plan["operatorRequest"], "environment", "agt-prod")
        require(plan["operatorRequest"]["candidate"], "commit", evidence["commit"])
        for name in ("api", "web"):
            ref = plan["operatorRequest"]["candidate"][name + "Image"]
            if ref.rsplit("@", 1)[-1] != evidence["digests"][name]:
                raise DeployError(f"PROD {name} differs from DEV release")
        for service in ("operations-server", "operations-agent"):
            if readiness["operationsImages"][service].rsplit("@", 1)[-1] != evidence["digests"][service]:
                raise DeployError(f"PROD {service} differs from DEV release")
        require(readiness, "runnerImageDigest", evidence["digests"]["runner"])
        for artifact in ("engine", "agent_host", "gate_worker"):
            item = readiness["networkedArtifacts"][artifact]
            require(item, "commit", evidence["commit"])
            if not hex_value(item.get("sha256"), 64) or not item.get("ref"):
                raise DeployError("retained networked artifact identity is missing")
        if not readiness["networkedReviewImages"]:
            raise DeployError("retained review images are missing")
        return {
            "project": config["project"], "deployment": evidence["deployment"],
            "releaseId": evidence["releaseId"], "commit": evidence["commit"], "digests": evidence["digests"],
            "qualificationSha256": evidence["qualificationSha256"], "planSha256": plan_digest,
            "readinessSha256": readiness_digest, "soakStartedAt": evidence["soakStartedAt"],
            "soakFinishedAt": evidence["soakFinishedAt"], "planExpiresAt": plan["expiresAtUtc"],
            "schemaCompatible": readiness["schemaCompatible"], "rollbackApproved": readiness["rollbackApproved"],
        }, readiness
    except (proof.ScriptError, OSError, TypeError, KeyError, ValueError) as failure:
        raise DeployError(f"PROD qualification held: {failure}") from failure


def send(config, action, body):
    try:
        token = read_owner_token(config["tokenFile"], "PROD deploy reporter")
    except (proof.ScriptError, OSError) as failure:
        raise DeployError("PROD deploy reporter credential is unavailable") from failure
    opener = request.build_opener(request.ProxyHandler({}), NoRedirect())
    target = config["origin"] + "/api/instance/deploy/promotions/" + action
    headers = {"Authorization": "Bearer " + token, "Content-Type": "application/json"}
    try:
        with opener.open(request.Request(target, json.dumps(body).encode(), headers), timeout=150 if action == "propose" else 15) as response:
            return json.load(response)
    except (OSError, ValueError, error.HTTPError) as failure:
        raise DeployError("PROD promotion authority is unavailable") from failure


def authorize(config, state, plan, plan_digest, now, propose, qualification=None):
    evidence, readiness = qualification if qualification is not None else qualify(config, state, plan, plan_digest, now)
    response = send(config, "propose" if propose else "check", evidence)
    require(response, "planSha256", plan_digest)
    if response.get("approved") is not True or not response.get("decisionId"):
        raise DeployError("PROD promotion held: " + str(response.get("reason", "decision unavailable")))
    if "promotionDecisionId" in state:
        require(response, "decisionId", state["promotionDecisionId"])
    state["promotionDecisionId"] = response["decisionId"]
    state["promotionEvidence"] = evidence
    state["promotionArtifacts"] = readiness["networkedArtifacts"]
    state["promotionReviewImages"] = readiness["networkedReviewImages"]
    state["promotionOperationsImages"] = readiness["operationsImages"]


def recheck(manifest, state):
    if config := configured(manifest):
        authorize(config, state, state["promotionPlan"], state["planSha256"], dt.datetime.now(dt.timezone.utc), False)


def verify_live(manifest, state, phase):
    """G5 receipts come from an operator-approved, bounded read/canary command."""
    if config := configured(manifest):
        try:
            result = subprocess.run(config["verifyCommand"] + [phase, state["commit"], state["planSha256"]],
                                    capture_output=True, text=True, timeout=120, check=True)
            receipt = json.loads(result.stdout)
        except (subprocess.SubprocessError, OSError, ValueError, TypeError) as failure:
            raise DeployError("PROD verification command failed") from failure
        require(receipt, "phase", phase)
        require(receipt, "commit", state["commit"])
        require(receipt, "planSha256", state["planSha256"])
        if receipt.get("edgeAvailable") is not True:
            raise DeployError("PROD verification requires edgeAvailable=true")
        require(receipt, "serverDigests", {key: state["promotionEvidence"]["digests"][key]
                                           for key in ("api", "web", "operations-server", "operations-agent")})
        if phase == "fleet":
            require(receipt, "digests", state["promotionEvidence"]["digests"])
            if receipt.get("workerReceipts") is not True or receipt.get("authorizedCanary") is not True:
                raise DeployError("PROD verification requires worker receipts and an authorized canary")
        checked = proof.instant(receipt["checkedAt"])
        if not dt.timedelta(0) <= dt.datetime.now(dt.timezone.utc) - checked <= dt.timedelta(minutes=1):
            raise DeployError("PROD verification receipt is stale")
        state.setdefault("promotionVerification", {})[phase] = receipt


def report(manifest, state, report):
    if config := configured(manifest):
        send(config, "record/" + parse.quote(state["promotionDecisionId"], safe=""), report)
