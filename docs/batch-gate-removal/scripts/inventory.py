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
# Only reviewed, dedicated files enter the savings estimate. Unknown files
# keep their coverage until the actions below have been reviewed again.
retire = {
    "BatchFlightClaimPolicyTests.cs": "Batch flight expiry, heartbeat and retry decisions.",
    "BatchFormationPlannerDecisionTests.cs": "Look-ahead, formation thresholds and member replay selection.",
    "BatchFormationPolicyTests.cs": "Cohort selection, repacking and intent recovery.",
    "BatchGateFormationIntentTests.cs": "Durable repacking and exclusive batch generation ownership.",
    "BatchGatePilotServiceTests.FlightQueue.cs": "Formed batch order and pilot queue positions.",
    "BatchGatePilotServiceTests.Stacking.cs": "Speculative successors and ordered batch publication.",
    "BatchStackingPolicyTests.cs": "Eligibility and predecessor receipts for stacking.",
    "EmpiricalBatchPolicyTests.cs": "Calibration of batch size and admission risk.",
    "batch-flight-queue.spec.ts": "Positions in the retired batch panel.",
    "batch-settings.spec.ts": "Batch configuration form, advisor, scope and calibration.",
    "batch-isolation-hold.spec.ts": "Member hold during a batch isolation flight.",
    "batch-quarantine.spec.ts": "Quarantine list in the batch panel.",
}
# Move protected assertions in BGR-2 before BGR-4 removes the obsolete paths.
split = {
    "BatchGateReviewPlanTests.cs": "Keep merge-base sizing, test discovery, no-change and docs-only review. Replace strict deferral with per-card checks.",
    "BatchGatePilotServiceTests.IsolationRetry.cs": "Keep parsed red, red tip, missing report and infrastructure outcomes in per-card checks. Remove isolation flights.",
    "BatchGatePilotServiceTests.BaseCheck.cs": "Keep guard, targeted repeat and red baseline fallback. Remove reuse of a batch tip for new work.",
    "BatchGatePilotServiceTests.ReleaseAttribution.cs": "Keep imported integration repair and receipt checks. Remove formation and pilot release.",
    "BatchGateEngineAdmissionTests.cs": "Keep per-card wait, retry and deduplication. Retire batch ownership writes.",
    "BatchGatePilotServiceTests.TickReads.cs": "Keep Unchanged_accepted_integration_backstop_poll and its poll counters. Remove pilot, manifest, isolation and restart polling.",
    "BatchGateBaseCheckTests.cs": "Move GateNarrowCheckPlanTests and GateNarrowCheckRunnerTests. Replace batch baseline carry with exact-commit coverage.",
    "BatchGatePilotServiceTests.Formation.cs": "Keep per-card suite scope, tested SHA, machine slots and conflict handoff. Remove batch formation and paused ownership.",
    "BatchGatePilotServiceTests.Planning.cs": "Keep verification accounting, fetched diffs and stale-base safeguards. Remove look-ahead and deferred admission.",
    "BatchGatePilotServiceTests.FlightProgress.cs": "Keep diagnostic helpers through the last flight migration. Remove them with the last caller.",
    "BatchGatePilotServiceTests.FlightClaims.cs": "Keep per-task reservation identity and exclusion. Remove flight expiry and takeover.",
    "BatchGatePilotServiceTests.LaneIdle.cs": "Keep per-task reservation release and historical intervals. Remove pilot idle causes.",
    "BatchGatePilotServiceTests.Quarantine.cs": "Keep isolation of damaged records and restored reads. Remove pilot restart and panel state.",
    "BatchGateMalformedStateRouteTests.cs": "Keep corrupt manifest isolation in the reader. Remove the live state route.",
    "BatchGatePilotServiceTests.FlakySuspect.cs": "Keep repeat evidence, ledger and per-card rerun outcomes. Remove cohort isolation and regating.",
    "BatchGatePilotServiceTests.Eject.cs": "Keep recorded actor, reason and release fencing on restored data. Remove active ejection.",
    "BatchGateWaitingBatchTests.cs": "Keep the per-task handoff and status. Retire the wait for batch partners.",
    "BatchPlanParityTests.cs": "Keep requested provider and model fidelity in Engine tests. Remove batch decision snapshots and advisor calls.",
    "batch-detail-visibility.spec.ts": "Keep dependency holds, lane selection, execution badge and title on ordinary tasks. Remove membership and panel checks.",
    "batch-gate.spec.ts": "Keep task wait, suite refusal, focus return and evidence navigation. Remove batch panel, badges and settings.",
    "batch-interrupted-real-backend.spec.ts": "Keep interrupted evidence on task history. Remove live isolation panel and seeding.",
    "batch-isolation.spec.ts": "Keep card failure evidence and innocent-card checks. Remove isolation lane, panel and batch-specific labels.",
    "batch-record-quarantine.spec.ts": "Keep one actionable notice per unreadable record. Remove the panel action.",
    "batch-withdraw-confirm.spec.ts": "Keep confirmation and single submission on a refused move. Remove the batch withdrawal flag.",
    "batch-detail.spec.ts": "Keep task wait and evidence after release. Remove live membership and phase detail.",
    "batch-lane-admission.spec.ts": "Keep per-card refusal and wait reasons. Remove batch slot calculations.",
    "batch-lane-indicator.spec.ts": "Keep per-task queued and running counts. Remove batch lane totals.",
    "batch-member.spec.ts": "Keep review fix and per-task waiting reasons. Remove batch badges.",
    "batch-panel.spec.ts": "Keep issue creation, evidence links and per-task queue behavior. Remove panel actions and ranking.",
    "batch-per-task-gates.spec.ts": "Keep queue position and unavailable estimate in task status. Remove the panel fixture.",
    "batch-proven-red.spec.ts": "Keep evidence path privacy and missing artifacts. Remove batch component bindings.",
    "batch-gate.model.spec.ts": "Keep archive attribution, UTC formatting and evidence links. Remove live batch phase derivation.",
    "batch-gate.service.spec.ts": "Keep history decoding, malformed responses and evidence. Remove state polling and batch writes.",
    "task-live-status.component.spec.ts": "Keep queue position, host and running status with and without live data. Remove paused batch wording.",
    "owner-day-real-backend.spec.ts": "Keep service worker bypass for evidence text. Remove the live panel walkthrough.",
    "GateResultApplierContractTests.cs": "Keep non-batch decisions in a neutral host. Remove only batch result effects.",
    "GateResultShadowObservationTests.cs": "Keep ordinary shadow comparisons. Replace the pilot fixture and remove batch rows.",
    "FleetPipelineScenarioTests.cs": "Keep ordinary pipeline completion. Replace the pending batch check with per-card verification.",
    "GateRunLedgerTests.cs": "Keep usage, attribution and old rows. Replace the active batch lease fixture.",
    "TestingStrategySettingHandoffTests.cs": "Keep transitions, cancellation and integration. Replace batch handoff with per-card strict.",
    "TestingStrategyTests.cs": "Keep testing modes and defaults. Replace strict batch selection with the per-card suite.",
    "GateSubjectKindRulesTests.cs": "Keep ordinary wire kinds and old evidence decoding. Retire new batch dispatch.",
}
protected = {"BatchGateProbeClassifierTests.cs", "GateShardVerdictPolicyTests.cs"}


def disposition(p):
    name = Path(p).name
    if name in retire:
        return "strict"
    if (name in split or name in protected or name == "EngineBatchAdmission.cs"
            or "/batch-per-task-gates/" in p or "/batch-lane-admission/" in p):
        return "shared"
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
        name = Path(p).name
        if name in retire:
            return "retire"
        if name in protected:
            return "keep"
        if (name in split or group != "shared" or dedicated.search(p) or "Batch" in p
                or re.search(r"BatchGatePilotServiceTests|[Bb]uildTestDeferredToBatch|/batch-gate/|"
                             r"BatchGateStore|[Bb]atchGate[.:]|[Bb]atchGateService|BatchPhase", files[p])):
            return "rewrite"
        return "keep"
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
        name = Path(p).name
        if name in split or name in retire:
            result["scope"] = split.get(name) or retire[name]
        if result["action"] == "retire" and p.endswith(".cs"):
            facts = body.count("[Fact]")
            inline = body.count("[InlineData(")
            member = 0
            if "[MemberData" in body:
                # The sole data source yields one row per durable write.
                assert name == "BatchGateFormationIntentTests.cs"
                member = int(re.search(r"const int RepackWrites = (\d+)", body)[1])
            assert body.count("[Theory]") == len(re.findall(
                r"\[Theory\]\s*\[(?:InlineData|MemberData)", body))
            result["cases"] = facts + inline + member
    return result


rows = [row(p) for p in sorted(hits)]


assert {Path(r["path"]).name for r in rows if r["action"] == "retire"} == set(retire)
assert all(r["scope"] for r in rows if r["action"] == "retire")
assert len([r for r in rows if r["action"] == "retire"]) == len(retire)
assert {Path(r["path"]).name for r in rows if r["action"] == "rewrite"} >= set(split)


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
    candidates = [r for r in rows if r["action"] == "retire" and select(r["path"])]
    summary["options"][name]["backend"] = total([r for r in candidates if r["path"].endswith(".cs")])
    summary["options"][name]["backend"]["cases"] = sum(r.get("cases", 0) for r in candidates)
    summary["options"][name]["web"] = total([r for r in candidates if r["path"].endswith(".ts")])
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
