"""AGT-5779. Run with Python 3.10+ from the repository root on clean develop sources.

Read tracked sources, never generated build trees. References include tests,
comments and strings. They are review leads, not proof of dynamic reachability.
"""
import json
import re
import subprocess
import sys
from collections import defaultdict
from pathlib import Path


def git(*args):
    return subprocess.check_output(["git", *args], text=True)


rev = sys.argv[1] if len(sys.argv) > 1 else "develop"
sha = git("rev-parse", rev).strip()
names = git("ls-tree", "-r", "--name-only", sha).splitlines()
seed = re.compile(
    r"batch[-_ ]?gate|batchPlan|defer(?:red)?ToBatch|batchIsolation|batchFlight|batchFormation|"
    r"batchLane|batchPreCheck|batchIntegrationReservation|batchReplay|batchPhase|batchStacking|"
    r"batchBaseRed|batchMember|batchTriage|activeBatch|batchOwnership|batchPilot|batchRunId|"
    r"batchCandidate|batch-(?:plan|pilot|formation|base|isolation|pre-check|candidate|flight|queue|ownership|policy)|"
    r"gateRunLedger|claimedBatch|engineBatchAdmission|perTaskFallback|testingStrategies\\.Strict|"
    r"batch(?:Id|Manifest|Publication|Verdict|RiskModel|Advisor|Scope|Pending|Subject|RunRecord|Admission|Intent)|"
    r"batch-(?:map|member|formation|record|infrastructure|detail|withdraw)|batch-(?:run|result):", re.I)
decl = re.compile(r"\b(?:class|struct|interface|enum|record(?:\s+(?:class|struct))?|type)\s+([A-Z]\w+)")
word = re.compile(r"[A-Za-z_]\w*")
source = {".cs", ".ts", ".html", ".scss", ".js", ".mjs", ".py", ".sh", ".csproj",
          ".json", ".yml", ".yaml", ".md", ".txt", ".ps1", ".css", ".props", ".targets", ".csx"}
docs = (".agents/", ".claude/", "docs/", "prompts/", ".github/")
files = {}
definitions = defaultdict(set)
if git("diff", "--name-only", sha, "--", ".", ":(exclude)docs/batch-gate-removal"):
    raise SystemExit("Run in a checkout matching the requested commit outside the Dossier.")
for path in names:
    if path.startswith("docs/batch-gate-removal/"):
        continue
    if (Path(path).suffix not in source and not seed.search(path)
            and not path.startswith("deploy/compose/scripts/")):
        continue
    content = Path(path).read_text(encoding="utf-8", errors="replace")
    if path.startswith(docs) or path.endswith(".md"):
        if seed.search(path) or seed.search(content):
            files[path] = content
        continue
    files[path] = content
    if path.endswith((".cs", ".ts")) and (seed.search(path) or "/BatchGate/" in path
                                            or "BatchGate" in content or "batchGate" in content or "Batch" in content):
        for line in content.splitlines():
            if not line.startswith((" ", "\t", "/")) or "Batch" in line:
                definitions[path].update(decl.findall(line.split("//")[0]))

# Common nested names (e.g. Entry) also occur in unrelated subsystems.
# Keep the enclosing type and explicitly include the neutral gate services.
neutral = re.compile(r"(?:Gate|IGate|HostStorage|RefMutation|PerTask|FallbackGate|"
                     r"SameCode|IntegrationReservation|PendingIntegration|LedgeredBuild|"
                     r"ActiveBatch|Batch|IBatch|IActiveBatch|ClaimedBatch|EngineBatch|"
                     r"EmpiricalBatch|MonolithBatch|TaskServerBatch|PerCardSuite|OpenAiBatch|AnthropicBatch)")
types = {name for p, declared in definitions.items() for name in declared
         if (seed.search(name) and not name.endswith(("Tests", "Test"))) or (neutral.match(name) and ("/BatchGate/" in p
             or "/batch-gate/" in p or seed.search(Path(p).name)))}
types.discard("BatchGate")


def kind(p):
    if p.startswith(".agents/"):
        return "skill"
    if p.startswith(docs) or p.endswith(".md"):
        return "doc"
    if re.search(r"\.Tests/|/test[s]?/|/e2e/|\.spec\.|\.test\.|/testing/|^testdata/", p):
        return "test"
    return "product"



# Review dispositions apply to functions within mixed files. Default to keeping
# the whole file and its tests when a non-batch contract may be involved.
# Shared and mixed files retained after reviewing their reference sets.
# Keep the pilot entry point until its strategy handoff has a new home.
# Review list for the services and mixed branches that must survive extraction.
# A matching test inherits the protected boundary even when it lives elsewhere.
shared = {
    'AccessSecurityStore.OperatorBatches.cs',
    'ActiveBatchMemberGuard.cs',
    'ActiveBatchMemberGuardPolicyTests.cs',
    'ActiveBatchMembership.cs',
    'BatchAdvisorModelUsageTests.cs',
    'BatchBaseRedPolicy.cs',
    'BatchBaseRedPolicyTests.cs',
    'BatchFlightFixtureProgressGuardTests.cs',
    'BatchGateAdvisorCarrierPolicy.cs',
    'BatchGateAdvisorCarrierPolicyTests.cs',
    'BatchGateBaseCheckPolicy.cs',
    'BatchGateBaseCheckTests.cs',
    'BatchGateCarryPolicy.cs',
    'BatchGateCarryPolicyTests.cs',
    'BatchGateCycleEvidence.cs',
    'BatchGateCycleEvidenceTests.cs',
    'BatchGateEngineApplierContractTests.cs',
    'BatchGateFallbackStallTests.cs',
    'BatchGateFallbackStormTests.cs',
    'BatchGateFlightQueue.cs',
    'BatchGateFormationOptions.cs',
    'BatchGateHostOutageTests.cs',
    'BatchGateHostStartupCostTests.cs',
    'BatchGateHostUnreachableTests.cs',
    'BatchGateIsolation.cs',
    'BatchGateIsolationStateTests.cs',
    'BatchGateIsolationTests.cs',
    'BatchGateLaneReleaseTests.cs',
    'BatchGateLeaseService.cs',
    'BatchGateLeaseServiceTests.cs',
    'BatchGateLookAheadPlanner.cs',
    'BatchGateLookAheadPlannerTests.cs',
    'BatchGateOwnershipStore.cs',
    'BatchGatePilotReportTests.cs',
    'BatchGatePilotService.BaseCheck.cs',
    'BatchGatePilotService.FallbackAdmission.cs',
    'BatchGatePilotService.FallbackWaits.cs',
    'BatchGatePilotService.FlightLiveness.cs',
    'BatchGatePilotService.HostOutage.cs',
    'BatchGatePilotService.Invariants.cs',
    'BatchGatePilotService.PerTaskCandidate.cs',
    'BatchGatePilotService.Planning.cs',
    'BatchGatePilotService.PreChecks.cs',
    'BatchGatePilotService.QueueStalls.cs',
    'BatchGatePilotService.Shutdown.cs',
    'BatchGatePilotService.StrategySwitch.cs',
    'BatchGatePilotService.SuiteRefusals.cs',
    'BatchGatePilotService.cs',
    'BatchGatePilotServiceTests.DiskPressure.cs',
    'BatchGatePilotServiceTests.FallbackRecovery.cs',
    'BatchGatePilotServiceTests.FallbackStorm.cs',
    'BatchGatePilotServiceTests.FlightLiveness.cs',
    'BatchGatePilotServiceTests.MergedTreeFallback.cs',
    'BatchGatePilotServiceTests.SuiteRefusals.cs',
    'BatchGatePilotServiceTests.cs',
    'BatchGatePolicy.cs',
    'BatchGatePolicyTests.cs',
    'BatchGatePreCheckPolicy.cs',
    'BatchGatePreCheckPolicyTests.cs',
    'BatchGatePreCheckTests.cs',
    'BatchGateProbeClassifier.cs',
    'BatchGateProbeClassifierTests.cs',
    'BatchGateReviewPlanTests.cs',
    'BatchGateReviewVerificationCount.cs',
    'BatchGateRiskModel.cs',
    'BatchGateRiskModelTests.cs',
    'BatchGateRunningWatchdogTests.cs',
    'BatchGateSelectionIntegrationTests.cs',
    'BatchGateServiceRestartTests.cs',
    'BatchGateStartPolicy.cs',
    'BatchGateStartPolicyTests.cs',
    'BatchGateStartupCostTests.cs',
    'BatchGateStateRecords.cs',
    'BatchGateStorageRoot.cs',
    'BatchGateStorageRootTests.cs',
    'BatchGateStore.FallbackCauses.cs',
    'BatchGateStore.FallbackStalls.cs',
    'BatchGateStrategySwitchTests.cs',
    'BatchGateSubjectAuthority.cs',
    'BatchGateVerificationProjectionTests.cs',
    'BatchIntegrationReservationService.cs',
    'BatchIntegrationReservationServiceTests.cs',
    'BatchIsolationGuard.cs',
    'BatchIsolationGuardTests.cs',
    'BatchLaneAdmission.cs',
    'BatchLaneAdmissionTests.cs',
    'BatchMoveEndpoints.cs',
    'BatchMoveJob.cs',
    'BatchPhaseTransitionPolicy.cs',
    'BatchPhaseTransitionPolicyTests.cs',
    'BatchPlanContracts.cs',
    'BatchPreCheckPlanner.cs',
    'BatchPreCheckPlannerTests.cs',
    'BatchReplayPolicy.cs',
    'BatchTriageEndpoints.cs',
    'BatchTriagePolicy.cs',
    'BatchTriagePolicyTests.cs',
    'BatchTriageReader.cs',
    'ClaimedBatchGateRunner.cs',
    'ClaimedBatchGateRunnerTests.cs',
    'DecisionDeskBatchTests.cs',
    'FallbackGateEvidence.cs',
    'GateAuthorityTests.cs',
    'GateHostOutageMonitor.cs',
    'GateQueueStallMonitor.cs',
    'GateRunLedger.cs',
    'GateRunLedgerTests.cs',
    'GateSubjectKindRulesTests.cs',
    'HostStorageRetention.Confinement.cs',
    'HostStorageRetention.Directory.cs',
    'HostStorageRetention.cs',
    'OperatorApprovalFlowTests.Batches.cs',
    'OperatorBatchService.cs',
    'OperatorBatchTriageTests.cs',
    'PerTaskFallbackCause.cs',
    'PerTaskFallbackPolicy.cs',
    'RefMutationLeaseService.cs',
    'owner-day-real-backend.spec.ts',
}
history = re.compile(
    r"BatchGateStore(?:\.|Tests)|BatchGateDurable|BatchGateCaptured|BatchGateInstance|"
    r"BatchGateEvidenceReader|BatchMemberTimeline|BatchLaneIdle|BatchGateRead|BatchGateStateSnapshot|"
    r"BatchGatePilotSnapshot|BatchGateFailure|BatchPhase\.cs|FullCheckEvidence|"
    r"BatchGatePublicationRecovery|BatchGatePilotService\.Publication|BatchGatePilotService\.Settlement")
planner = re.compile(r"BatchGateLookAhead|BatchFormation|BatchGatePolicy|BatchPlan|BatchFlight|"
                     r"BatchGateStart|BatchGateAdvisor|EmpiricalBatch|BatchGateRisk|BatchStacking|"
                     r"BatchGateFlight|BatchGatePilotServiceTests\.(Formation|Planning|Flight|Stacking)")
dedicated = re.compile(r"BatchGate|batch-gate|BatchPlan|BatchFlight|BatchFormation|EmpiricalBatch|"
                       r"BatchBaseRed|BatchPreCheck|BatchIsolation|BatchPhase|BatchStacking|"
                       r"BatchReplay|ActiveBatchMember|EngineBatchAdmission|batch-isolation|"
                       r"operator-batch-gate|batch-withdraw|batch-plan|batch-policy|BatchTriage")
rewrite = re.compile(r"Strategy|Admission|Fallback|PilotServiceTests(?:\.cs|\.(?:Recovery|Release|Orphan|"
                     r"Fault|Shutdown|Base|Scenario|Eligibility|Infrastructure|Merged|Operator))|"
                     r"Publication|Storage|Host|Stall|Isolation|Shutdown|Recovery|Cancellation|"
                     r"Engine|BaseCheck|ActiveBatch|BatchGateStore|Replay|Triage|Guard|Carry|"
                     r"BatchGatePilotReport|BatchGateReview|PhaseTransition|PreCheck|Lease|"
                     r"Isolation|GateSubject|BatchLane|Integration|Claimed|BatchGatePolicy")


def disposition(p):
    name = Path(p).name
    if name in shared or re.search(
            r"Fallback|PerTask|GateSubject|HostStorageRetention|RefMutationLease|"
            r"BatchGateProbeClassifier|GateRunLedger|BatchIntegrationReservation|BatchLaneAdmission|"
            r"ActiveBatch|BatchIsolationGuard|BatchPlanContracts|BatchPhaseTransition|BatchPreCheck|"
            r"BatchGateCarry|BatchGateIsolation|BatchGateStorageRoot|BatchGateCycleEvidence|"
            r"BatchGatePreCheck|BatchGateBaseCheck|BatchGateReviewVerification|BatchBaseRed|"
            r"BatchGateStrategy|BatchGateHost|BatchGateFlightLiveness|BatchFlightFixture|"
            r"BatchGateSelection|BatchGatePilotReport|BatchGateSubjectAuthority|GateHostOutage|GateQueueStall", name):
        return "shared"
    if history.search(name) or "BatchGateRead" in name or "FullCheckEvidence" in name:
        return "history"
    if "/operator-batch-gate/" in p or dedicated.search(name) or "/BatchGate/" in p or "/batch-gate/" in p:
        return "strict"
    # Mixed consumers keep their ordinary work. Review each legacy branch.
    return "shared"


def action(p, k, group):
    if k in ("doc", "skill"):
        return "archive" if group == "strict" else "update"
    if k == "test":
        if "ProbeClassifier" in p or "GateRunLedger" in p:
            return "keep"
        if (group == "strict" and not rewrite.search(Path(p).name)
                and not p.endswith(("States.cs", "fixtures.ts"))):
            return "retire"
        return "rewrite" if group == "history" or dedicated.search(p) or "Batch" in p else "keep"
    return {"shared": "keep/split", "strict": "retire feature", "history": "extract reader"}[group]


def area(p):
    if p.startswith("frontend/"):
        return "web"
    if p.startswith(("contracts/", "orchestration-decisions", "orchestrator-engine", "task-server")):
        return "decisions and wire"
    if p.startswith(("tools/", "scripts/", "deploy/", ".agents/")):
        return "operations"
    if "/BatchGate/" in p:
        return "gate directory"
    return "other consumers"


refs = defaultdict(dict)
hits = {}
for path, content in files.items():
    by_type = types.intersection(set(word.findall(content)))
    match = seed.search(path) or (None if by_type else seed.search(content))
    if not match and not by_type:
        continue
    hits[path] = sorted(by_type) or [match.group()]
    if by_type:
        for line_no, line in enumerate(content.splitlines(), 1):
            for name in by_type.intersection(word.findall(line)):
                refs[name].setdefault(path, line_no)


def callers(p):
    # For partial classes the caller owns the type, possibly across many files.
    found = {}
    for symbol in sorted(definitions[p] & types):
        for other, line in refs[symbol].items():
            if other == p or kind(other) != "product":
                continue
            if p.endswith(".cs") != other.endswith(".cs"):
                continue
            if not other.endswith((".cs", ".ts", ".html")):
                continue
            if p.endswith(".cs") and Path(other).name.split(".")[0] == Path(p).name.split(".")[0]:
                continue
            found.setdefault(other, f"{other}:{line} ({symbol})")
    return found


def dependency(p):
    for name in hits[p]:
        if name in refs and name not in definitions[p]:
            return f"{p}:{refs[name][p]} ({name})"
    return None


def witness(p, incoming):
    if incoming:
        other = min(incoming, key=lambda x: ("StoredFiles" in x, "/BatchGate/" in x, disposition(x) != "shared", x))
        return incoming[other]
    if p.endswith((".html", ".scss")):
        component = str(Path(p).with_suffix(".ts"))
        for i, line in enumerate(files.get(component, "").splitlines(), 1):
            if Path(p).name in line:
                return f"{component}:{i} (component asset)"
    for i, line in enumerate(files[p].splitlines(), 1):
        if line.strip().startswith(("//", "*", "using ", "namespace ", "/*")):
            continue
        token = seed.search(line)
        if token or set(hits[p]).intersection(word.findall(line)):
            return f"No external type caller found. Site {p}:{i}"
    return "No type caller found"


def row(p):
    k = kind(p)
    group = disposition(p)
    incoming = callers(p)
    body = files[p]
    result = dict(path=p, kind=k, lines=len(body.splitlines()), group=group,
                  action=action(p, k, group), area=area(p), matches=hits[p])
    if k == "product":
        result.update(caller=witness(p, incoming), callers=sorted(incoming.values()), uses=dependency(p))
        if group == "strict":
            result["review"] = ("Remove only the batch branch at every listed boundary. Keep the host."
                                if any(disposition(other) != "strict" for other in incoming)
                                else "Internal references only" if incoming else "Check implicit wiring before retirement")
    if k == "test":
        result["declarations"] = len(re.findall(r"^\s*\[(?:Fact|Theory)\b" if p.endswith(".cs")
                                                else r"^\s*(?:it|test)\s*\(", body, re.M))
    return result


rows = [row(p) for p in sorted(hits)]


def total(selected):
    return {"files": len(selected), "lines": sum(r["lines"] for r in selected),
            "declarations": sum(r.get("declarations", 0) for r in selected)}


summary = {"develop": sha, "command": "python3 -I docs/batch-gate-removal/scripts/inventory.py " + sha,
           "totals": {}, "options": {}}
for k in ("product", "test", "doc", "skill"):
    subset = [r for r in rows if r["kind"] == k]
    summary["totals"][k] = {g: total([r for r in subset if r["group"] == g])
                             for g in ("shared", "history", "strict")}
    if k not in ("product", "test"):
        continue
    for label, criteria in [
        ("path", lambda p: "BatchGate" in p and p.endswith(".cs")),
        ("typesOutside", lambda p: "BatchGate" not in p and p.endswith(".cs") and any(t.startswith(("BatchGate", "IBatchGate")) for t in hits[p] if t in types)),
        ("outside", lambda p: "BatchGate" in files[p] and "BatchGate" not in p and p.endswith(".cs")),
        ("literal", lambda p: "BatchGate" in files[p] and p.endswith(".cs")),
        ("backend", lambda p: p.startswith("backend/") and "/BatchGate/" not in p and "BatchGate" in files[p]),
    ]:
        summary[k + "-" + label] = total([r for r in subset if criteria(r["path"])])
for name, select in (("all", lambda p: True), ("planner", lambda p: planner.search(Path(p).name))):
    summary["options"][name] = {
        k: total([r for r in rows if r["kind"] == k and r["group"] == "strict"
                  and select(r["path"]) and (k == "product" or r["action"] == "retire")])
        for k in ("product", "test")}
summary["testActions"] = {a: total([r for r in rows if r["action"] == a])
                          for a in ("retire", "rewrite", "keep")}
summary["areas"] = {a: total([r for r in rows if r["area"] == a and r["kind"] == "product"])
                    for a in sorted({r["area"] for r in rows if r["kind"] == "product"})}
summary["outsideGate"] = total([r for r in rows if r["kind"] == "product" and r["path"].startswith("backend/")
                               and "/BatchGate/" not in r["path"] and any(name in types and "BatchGate" in name for name in r["matches"])])
summary["outsideTests"] = total([r for r in rows if r["kind"] == "test" and r["path"].endswith(".cs")
                                and "BatchGate" not in r["path"] and any(name in types and "BatchGate" in name for name in r["matches"])])
print(json.dumps({"summary": summary, "files": rows}, indent=2))
print(json.dumps(summary, indent=2), file=sys.stderr)
