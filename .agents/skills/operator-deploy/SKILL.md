---
name: operator-deploy
description: Operator runbooks 1 and 6 - server-first deploy and develop stop from an environment fault.
trigger: user
mutates_code: false
mutates_queue: true
---

# Skill: Operator runbooks: deploy and develop stop

Operator runbooks 1 and 6: server-first deploy and develop stop from an environment fault. Read the [operator core](../operator/SKILL.md) first; it holds when to invoke, the package overview and the watch loop.

## Runbooks

Each runbook starts with a read, acts with the smallest operation, and ends
with a log entry. Use `--json` when you parse the output: stdout is then
exactly one JSON document, on success and on failure, and notes go to stderr.
Send a large `put` or `post` body with `--body-file FILE` or `-` (stdin), not
as an argument. In Git Bash, write API paths without the leading slash
(`studio-op get api/clients`).

### 1. Server-first deploy

Deploy a gate-verified release to the installation. The networked deploy
script runs this order itself; the steps below are the same order by hand
([deploy drain procedure](../../../docs/operations/deploy-drain-procedure.md)).

0. `studio-op host drain <runner>` (name or id, see `studio-op hosts`) for every
   runner identity on the hosts you will update. Repeat
   `studio-op host status <runner>` until no review
   is running, and read `studio-op triage` until no batch is forming,
   green or publishing.
1. `studio-op preflight deploy`. On exit 8 stop: each blocker
   (`pending-push`, `flight-publishing`, `card-mid-commit`) must clear first.
   Run the matching runbook or wait, then read preflight again.
2. `studio-op deploy plan --target-version <version> --window 30`. Read the
   steps: `drain`, `task-server`, `readiness`, `engine`, `hosts`, and
   `expiresAtUtc`.
3. Execute the steps in that order inside the window, through the typed host
   operations the Owner granted. Hosts follow the server in the same window; a
   host refuses a protocol newer than its server, so never update a host first.
4. After each host is updated and verified, `studio-op host resume <runner>`
   for its runner identities.
5. When the window expired before the last step, the plan is void: run
   preflight and make a new plan.
6. `studio-op log append --kind did --project <project> --text "Deployed <version>: plan <id>, steps done in order."`

Overriding a preflight blocker is T2 and stays with the Owner.

### 6. Develop stop from an environment fault

Develop is stopped, only repair cards integrate, and the red post-merge run did
not have the reference test envelope
([runbook](../../../docs/operations/develop-stop-environment-fault.md)).

1. Recognise it: read `GET /api/runner/post-merge/projects/<project>`. The stop
   text names `TestEnvelopeCanaryTests`, or the red receipt in `runs` has
   `envelope.cgroupKind` `unavailable` or `envelopeCanaryPassed: false`. No
   newer run follows because the tip already has a receipt.
2. Do not create a repair card for it and do not move cards past the stop.
3. Only the Owner lifts the stop. Open the approval request:
   `studio-op post-merge lift-stop --project <project> --reason "<host> ran without the reference envelope"`.
   Exit 12 means the Owner decides it in Studio (or chooses "Lift develop
   stop: environment fault" in Needs you directly). Once approved, repeat the
   same command with `--approval <id>`.
4. The lift requests a fresh post-merge run of the current tip. To ask for one
   without a lift, for example after the host was repaired:
   `studio-op post-merge run-again --project <project> --reason "<why>"`.
5. Hand the host to the Owner: a coding host reporting
   `test-envelope=unavailable` on its `coding:post-merge` capability needs a
   delegated cgroup subtree or post-merge disabled.
6. `studio-op log append --kind did --project <project> --text "Develop stop lifted as environment fault (run <id>); fresh run requested."`
