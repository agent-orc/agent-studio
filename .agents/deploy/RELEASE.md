# Release

## How to deploy

Agent Studio uses deploy class **K3** (owner decision E5, 19 December 2026).
Every deploy requires an explicit approval click in Studio by the signed-in
Owner. The Owner sets the deploy class in Project settings. The Release manager
prepares the release and requests approval for the specific candidate.

The Release manager selects the candidate from `develop`, checks its integration
and verification evidence, and cuts the release at a fixed commit. The candidate
identifies the included cards and the exact artifacts to deploy. Use that same
commit for the builds, verification and deployment. Once the Owner approves the
candidate in Studio, the Release manager coordinates the deploy run and the
Deployment and hosting team member operates the installation.

Use the [Studio deploy runbook](../../docs/operations/setup/studio-deploy.md) for
the existing Docker deployment chain on the Studio, gate and review hosts.

For the class and approval contract, see [Project deploy classes](../../docs/concepts/deployment-first-class.md#project-deploy-classes-agt-5141).

## What to watch for

Follow the runbook's stop conditions. Check build identities and compatibility
catalog entries, the batch switch window, the idle integration lane and the
production-data preflight. Watch the API health during the switch and the
agent-host and review-host rollouts. A failed or incomplete prerequisite holds
or stops the attempt according to the runbook. Preserve evidence of partial
rollouts and any drained services that need repair.

## How to verify

The chain verifies the exact candidate on the gate host before the switch,
including the .NET and Angular builds, full test suites, guards and lint.
Follow the [chain verification and health checks](../../docs/operations/setup/studio-deploy.md#chain),
including its documented refusal and exception procedure. After the switch,
check the installed component identities, API health, runner services and final
compatibility catalog as specified there. The chain also
[watches the new version](../../docs/operations/setup/studio-deploy.md#checks-and-watch)
for 30 minutes. After that the
[runner hosts](../../docs/operations/setup/studio-deploy.md#runner-hosts) follow one
after the other. A late or sleeping host stays closed and does not change the
result of the server switch.

K3 permits Production directly after a green check and Owner approval. If a
separate Stage environment is declared, verify the same candidate there and
include the observed Stage result in the evidence presented for approval. The
production-data preflight in the chain runs for the production deployment.

The Release manager records every deploy attempt, including stopped, failed,
partial and rolled-back attempts, within 30 minutes after it ends. Use the
[deploy record runbook](../../docs/operations/deploy-records.md) for the actual
commits, component versions, observed steps, timestamps, outcome and outage.
Keep the stable attempt ID and the saved record for replay if reporting fails.

The deploy service sends the Owner a short message about each version. It uses
the plain-language texts of the cards. To say it better, write one text for the
commit before the switch, see
[Summary of the Release manager](../../docs/operations/studio-versions.md#summary-of-the-release-manager).
The switch does not wait for it.

## How to roll back

Follow [Recover an interrupted attempt](../../docs/operations/setup/studio-deploy.md#recover-an-interrupted-attempt).
The chain restores the previous server configuration and services on switch
failure and verifies their health. It does the same when a check fails twice in
a row during the watch, and then excludes the version or sets the hold. After a restart of the server the resume
unit does the same. For a partial deployment or the phase `needs-operator`,
reconcile the observed installed releases, recovery marker and drained services
before repair or retry. Keep the actual rollback outcome and restored
release in the deploy record. A separately requested deployment or rollback
requires the Owner's approval under K3. The chain's existing automatic recovery
remains part of the approved attempt.
