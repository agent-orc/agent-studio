# Deploy host API contract

The deploy host polls Studio for work created from a release's committed
`.agent-studio/project.yml` schema 2 definition. The release stores the effective
environment declarations and the ordered SSH deploy steps. Existing
`docs/deployments/environments/*.json` files are checked for divergence;
schema 2 supplies effective environments and SSH targets when they are absent.
Release creation refuses a declaration that diverges from schema 2. See the
[project deployment definition](../domains/pipeline.md#project-deployment-definition-p1)
for migration and validation.

The API uses JSON with camel-case property names. On a networked installation,
the deploy host routes require HTTPS and a Runner service bearer with `runner.deploy`.
The claim request's `hostId` must equal the enrolled Runner principal's ID.
The job report and step-log routes additionally require the current claim's `leaseToken`;
the token is a claim capability and must stay out of operator logs and UI
responses. The public demo denies these execution routes.

| Method and path | Request | Response |
|---|---|---|
| `POST /api/deploy/jobs/claim` | `{ "hostId": "runner_deploy_1" }`, with optional `jobId` | `200` with one `DeployJob`, or `200` with `null` when no matching job is claimable. A networked caller with a different enrolled host ID gets `403`. |
| `POST /api/deploy/jobs/{project}/{jobId}/log` | `{ "leaseToken": "...", "step": "deploy[0]:static-site", "message": "..." }` | `200` after appending the line to the deploy run; `409` if validation or the claim fails. |
| `POST /api/deploy/jobs/{project}/{jobId}/renew` | `{ "leaseToken": "..." }` | `200` after extending a live claim by five minutes; `409` for an expired or fenced token. |
| `POST /api/deploy/jobs/{project}/{jobId}/report` | `{ "leaseToken": "...", "healthy": true, "evidence": "health-ok", "steps": [{ "name": "deploy[0]:static-site", "succeeded": true }] }` | `200` after closing the job and reconciling the run; `409` for a stale token, invalid step sequence, or a job that is no longer claimed. |
| `GET /api/deploy/hosts/{hostId}/containers` | No body. The caller's enrolled Runner ID must equal `hostId`. | Last successful container template targets on this host, including deployments made before host observation was added. |
| `POST /api/deploy/hosts/{hostId}/observed-state` | Bounded per-environment Docker state, restart count, crash events and masked crash output. | `200` with the number of accepted observations. The caller's enrolled Runner ID must equal `hostId`. |

A bound runbook claim requires `runbookCapability: "bound-runbook-v1"` and a
`hostBinary` with `releaseId` and `moduleVersionId`. The job carries
`runbookScriptPlan` with `requiredCapability` and ordered `scripts` entries
containing `name` and lowercase SHA-256. Bound jobs leave the legacy
`runbookSteps` list empty. The server records the binary on each lease and
validates the script digests in the current lease's `runbookResults` before
accepting a report. Preflight refusal can report a single failed step with
`scriptError` of `runbook-script-missing`, `runbook-script-unreadable` or
`runbook-script-mismatch`. A mismatch includes the observed `scriptSha256`.

When a poll has no deploy job, the host inspects its listed containers and reads
the last 20 Docker log lines from stdout and stderr. It masks values found in
the container environment and common credential assignments before reporting;
Studio enforces a 20-line, 400-character-per-line bound and masks credential
assignments again. An observed crash loop opens or updates a durable environment
runtime incident and raises an Activity alert. A later running observation
closes the incident and records recovery. The project Operations view shows the
host restart count and last crash output even without application telemetry.
Observation is best effort: an unreadable target list, Docker inspect output
of an unexpected shape, or a refused or unreachable observed-state report is
written to the host's stderr and never fails the job-less poll. A container
whose inspect output cannot be read is reported as `failed`.

## Federated deploy claims

An updated deploy host adds `federatedDeployCapability: "federated-deploy-v1"`
to `POST /api/deploy/jobs/claim`. A federated job requires this capability.
With no matching job the claim returns the existing `200` with `null`.
A claimed federated container job carries `credentialMode: "federated"`,
`credentialLifetime: "short-lived"` and `federationTarget`. The latter
includes `id`, `kind`, `audience` and the non-secret provider settings
listed in the [setup guide](../../operations/setup/networked-deploy.md#federated-deploy-targets).
Stored-mode container jobs carry `credentialMode: "stored-secret"` and
`credentialLifetime: "long-lived"`. A missing mode from an older Studio
server uses the stored path. The claim freezes the federated target until the
job settles, including across a reclaim. A single schema 2 container step
uses the provider adapter and reports its existing `deploy[0]:container`
step name.

After reading artifact provenance, the runner requests its assertion from
`POST /api/runner/workload-identity/token`. It submits `federationTarget.id`
as `target`, `federationTarget.audience` as `audience` and the claimed
`project`, `id` (as `jobId`) and `leaseToken` under a `deploy-job`
workload. See the [issuer contract](../../operations/security/overview.md#workload-identity-issuer-wi-2)
for the response and approval checks. The provider exchanges use the issued
assertion without sending the Runner bearer or claim lease to the provider.

A federated failure reports `healthy: false` on the existing report route
with a recognized issuance code, or one of `federation-target-invalid`,
`federation-workload-unsupported`, `federation-issuer-refused`,
`federation-token-refused`, `federation-target-refused`,
`federation-target-redirect`, `federation-target-unreachable`,
`federation-target-timeout`, `federation-response-invalid`,
`federation-credential-lifetime-invalid`, or `federation-rollout-failed`.
Unrecognized report text is discarded. Federated results require a live lease.
Cloud deployments are excluded from the Docker container observation list.

## Run host identity and liveness

On the run host, start `agent-host --request-enrollment <installation-url>
--name <name> --purpose deploy` with one `--project <id>` for each project.
Hosts > Add host > Run host prepares the same command. The Owner compares the
host's code in Studio Access, can narrow the project list, and approves with
a second factor. The credential carries only `runner.deploy` and the approved
projects. The claim route skips jobs outside that list. The host writes its
runner ID (`runner_...`) to `installation.env`. The prepared script copies it
to `/etc/agent-runner/deploy.env` as `RUNNER_HOSTNAME`, which
`agent-runner-deploy.service` sends as its `hostId`. Use that ID or the host's
unique enrollment name as the environment's `targetHostId`. See
[Enroll a Runner](../../operations/setup/networked-task-server.md#enroll-a-runner).
Standalone Task Server join tokens create a different principal for coding
and review. The deploy API authenticates a Studio run host principal.

A run host sends no claim heartbeat. Its contact is its claims, renewals,
reports and run-target polls: each one stamps the identity's `lastSeenAt`, a
claim that returns a job also `lastClaimAt`, and a report `lastReportAt`.
`GET /api/deploy/run-hosts` lists every run host with a `state` of
`reachable` (contact within two minutes), `unreachable`, or `no-contact`;
Hosts shows each one as a "Run host" role row. `GET
/api/projects/{project}/environments` adds `runHosts`, the status of each
declared `targetHostId` under that id, resolving an enrollment name to its run
host, with `not-enrolled` for an id no run host holds, and
the Deploy area names that host and its state on each environment card.

The claim response supplies `id`, `project`, `environmentId`, `hostId`,
`artifact`, `template`, `destination`, `healthUrl`, `secretRefs`, `containerPort`,
`previousArtifact`, `status`, `leaseToken`, timestamps, and claim metadata.
It also carries a nullable `tenant`. Released jobs carry selected plain values
in `resolvedVariables` and a `secretVariableRefs` map from workload variable
name to provider entry name; secret values do not appear in the claim. Schema 2
jobs carry `sshSteps` and `artifacts` from the release snapshot. Each `sshSteps`
item contains its `step` (`static-site` or
`container`), `artifact`, `target`, destination (`directory` or `composeFile`
and `service`), `healthUrl`, `healthTimeoutSeconds`, and environment scope.
Non-release jobs may still carry `variables`; each one has a `name` and either
a plain `value` or a secret name in `secret`. The deploy host uses the snapshot,
not the repository's current working tree, to execute the
job. A claim for a release's environment goes to its currently registered host.
The SSH executor requires each step's `target` to equal that host. The
backend writes the routed host into every step's `target` when it queues the
job, so after a host change a rollback or redeploy of an older release runs on
the current host with the snapshot's artifact, paths and variables. Release
verification compares the snapshot steps with that same host substitution.
Schema 2 jobs use the `ssh-v2` template so an older deploy host refuses them
instead of running its local Docker or static template. Deploy the backend
before installing the new agent-host binary on deploy hosts. Then switch
projects to schema 2. The backend supports the old host's `/renew` 404
compatibility path during this rollout.
Artifact provenance still names the underlying `container` or `static` kind.
All SSH steps in one release must use the same artifact kind.

For a normal SSH deploy, the claim includes `sshCredentialMode` and
`sshCredentialLifetime`. An unconfigured target returns `stored-key`
and `long-lived`. Older responses missing the mode use the same path.
A target configured for `certificate` returns `short-lived` and only
accepts a claim containing `sshCredentialCapability: "ssh-deploy-certificate-v1"`.
An older runner leaves that job unclaimed. A reclaim preserves certificate
mode. Health-only retries do not authenticate over SSH.

### SSH certificate issuance

`POST /api/runner/workload-identity/ssh-certificate` takes the claimed job's
`project`, `jobId` and `leaseToken`, and the ephemeral Ed25519 `publicKey`.
It uses the same Runner bearer, deploy scope, project, host, live lease and
production approval checks as WI-2. The caller cannot select a different
deploy principal or SSH target. A successful no-store response contains
`certificate` (public OpenSSH certificate), `id` (revocation receipt ID),
`keyId`, `expiresAt`, `login`, `address`, `port`,
`trustHostCertificate`, `hostTrustKey` (the CA public key or pinned host
key), and the base64 OpenSSH KRL in `revocationList`. A fresh signature has
a new receipt and key ID. The runner keeps its private key local to the job.

An invalid body or public key returns 400 with `workload-invalid` or
`invalid-ssh-public-key`. Missing Runner credentials return 401
`runner-authentication-required`. A refused binding returns the WI-2
403 reason. A job that cannot use this endpoint returns 403
`ssh-certificate-mode-required`. The networked profile rejects HTTP with
426 `https-required`. Disabled issuance, invalid target settings, CA or
authority failures, and audit failures return 503 with `issuer-disabled`,
`ssh-target-unavailable`, `ssh-certificate-issuer-unavailable`, or
`audit-unavailable`. The runner treats any issuance or verification failure
as a deploy failure and uses no stored SSH credential.

The existing operator route `POST /api/hosts/{id}/certificates` accepts
`kind: "deploy-host"` with the enrolled target's configured host public key.
It returns the existing host receipt shape. The signature is a host
certificate for the target ID. An unregistered or incompatible target
returns 404 `ssh-deploy-host-not-enrolled`. An invalid kind or key returns
400 `invalid-host-certificate-request`. Omitting `kind` keeps the
operations user certificate behavior. Both the deploy runner and operator
receipts expose an `id` accepted as `certificateId` by the existing
`POST /api/hosts/{id}/certificates/{certificateId}/revoke` route, using the
same target ID as issuance. See the
[target setup](../../operations/setup/networked-deploy.md#ssh-deploy-certificates).

The built-in container template and SSH container executor use the registry
reference only after provenance verification with the job lease. For an
artifact under `ghcr.io`, set `STUDIO_ARTIFACT_REGISTRY` on the deploy poll
process to the internal OCI host and optional port. The executor replaces the
registry host while preserving the repository path and SHA-256 digest,
including on rollback of an older GHCR release. A missing or invalid mirror
setting fails before the target changes. For other private registries,
publish through the internal registry and record its digest reference in the
release. The Docker CLI uses the local Docker Engine socket at
`unix:///var/run/docker.sock`. The deploy service account needs access to
`/var/run/docker.sock` on the deploy host for the built-in container template
and local container observation. For an SSH container step, the SSH user needs
access to `/var/run/docker.sock` on the SSH target. The Docker target uses its
registry-specific machine TLS identity with an isolated Docker CLI
configuration. It stages the exact image before replacing a service and
disables pulls during activation. A failed stage leaves the running service
in place. SSH step logs and the local container executor's error output name
the unavailable image and the checks to make.

A tenant deployment requires a `tenantTargets[tenant]` entry in the release's
committed environment declaration. Its `destination` and `healthUrl` must be
distinct from the project target and every other tenant target. A missing or
colliding target is refused before queueing. The host uses a distinct container
name for a tenant template job. For SSH steps, it uses a tenant directory under
the declared static directory or compose file parent. A container SSH step
also supplies a stable tenant-specific Docker Compose project name. The host
checks that tenant's health URL and reports the result on that tenant's run.
Before a host claims the job, release verification checks the routed target,
SSH steps, plain variables and secret variable-name mappings against the
release snapshot for that tenant.
Tenant routing on an edge-hosted declaration is refused until the run target
supports an isolated tenant target.

One host receives one job at a time. A claim with `jobId` can lease only that
job and follows the same host, project, and eligibility checks. Omitting
`jobId` retains the host's normal queue order. A claim is live for five minutes; the host
renews it every minute while executing. A `409` renewal means the lease was
lost and cancels execution. The host retries network errors and other HTTP
failures for up to four minutes after its last successful renewal. A `404`
from an older backend means renewal is unsupported and allows that job to
finish. After expiry the same host can reclaim the job and receives a new
lease token. A job fails as `host-lost` after three claims without a report,
or after fifteen minutes without a report or reclaim. A
reclaimed, cancelled, or completed job rejects an old report. Schema 2 reports,
renewals, and step logs require a live, unexpired five-minute claim as well as
its token. A schema 1 host can report after five minutes without renewal only
while its original token has not been reclaimed and the job has not reached
`host-lost`. The host polls again
after `200 null`; it must not treat that response as a failure.
Legacy template health polling ends after 60 seconds and reports a health
failure if the URL has not recovered, even while the claim remains renewable.

For each SSH step, the host logs against its exact ordered name
`deploy[index]:kind`, where `index` is zero-based. A log message must be
nonempty, at most 512 characters, and contain no control characters; the step
name must be at most 80 characters and belong to the claimed job. The log
endpoint writes each accepted message into the corresponding deployment run.
It accepts at most thirty messages per job per minute. Failed SSH and SCP
commands contribute a bounded stderr tail with resolved variable values masked.
The report's `steps` is an ordered prefix of those same names. Only its last
entry may fail. `healthy: true` requires every step to appear and succeed.
The accepted evidence codes are `health-ok`, `health-http-failed`, and
`deploy-step-failed`; an unknown code is replaced with a bounded success or
failure code. The run shows each reported step result. A failed deploy can
queue the previous healthy artifact for rollback when no newer job is waiting
for that environment.

To resolve a schema 2 secret variable or a `secretVariableRefs` mapping, the deploy host calls
`POST /api/runner/secrets/resolve` with a Runner bearer, `purpose: "deploy"`,
`reference: "secret://{project}/{environmentId}/{secretName}"`, and a
`workload` of `{ "kind": "deploy-job", "project": "...", "jobId": "...",
"leaseToken": "..." }`. The secret provider verifies the live job lease
and scope before returning the value. The value must not be copied into a
deploy log, report, or release snapshot. The old host-local `secretRefs` store
remains for legacy template jobs; schema 2 SSH steps use the secret provider.
The workload receives the mapped variable name even when the provider entry
has a different name.

`agent-host deploy-poll <server-url> <host-id> <token-file> <artifact-store>
[secret-store]` makes one claim; `deploy-loop` repeats it every five seconds.
The host needs its artifact store, OpenSSH with pinned host keys, and access to
the secret provider route. The SSH target needs Python 3; container targets
also need Docker Compose. The host checks each step's health URL before starting
the next step, using its `healthTimeoutSeconds`, and reports a failed step when
health does not pass. Failed static copies remove remote staging before a retry.
The local SSH step limit is five minutes, longer than both remote compose
timeouts plus margin. A remote lock serializes each compose service or static
site switch. The remote helper starts Docker with a minimal environment and
refuses deploy variables that control Docker, Compose, dynamic loading, or
the executable search path. Static switches retain the latest three releases
and remove old temporary entries.
Operators read run state and logs through
`GET /api/projects/{project}/deploy/deployments/{deploymentId}` and
`GET .../log[?step=]`, without exposing the claim token.
