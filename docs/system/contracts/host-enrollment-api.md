# Host enrollment API

A host asks to join a networked Studio installation over HTTPS. An Owner
reviews the request, then the host redeems the approval to receive a runner
credential. For the CLI and Studio workflow, see
[Enroll a Runner](../../operations/setup/networked-task-server.md#enroll-a-runner).
For the existing one-time-code workflow, see
[Enroll with a one-time code](../../operations/setup/networked-task-server.md#enroll-with-a-one-time-code).

## Host routes

Send POST bodies as JSON. These routes require no Studio session or runner
bearer. Redemption authenticates with the host's proof. Responses carry
`Cache-Control: no-store`.

| Route | Request body | Success response |
|---|---|---|
| `POST /api/auth/runner-enrollment-request` | `{ name, purpose, cores, memoryBytes, operatingSystem, projects, proofHash }` | `200` with `{ id, comparisonCode, expiresAt }`. The request starts as `pending`. |
| `POST /api/auth/runner-enrollment-request/status` | `{ id }` | `200` with `{ status }`. |
| `POST /api/auth/runner-enrollment-request/redeem` | `{ id, proof }` | `200` with `{ runnerId, runnerName, credentialId, secret, scopes, expiresAt }`. |

Use the returned `id` in status and redeem requests. The `comparisonCode` is a
pair of four-digit uppercase hexadecimal groups separated by a hyphen. The
Owner compares it with the code displayed by the host. Generate `proof` by
hex-encoding 32 cryptographically random bytes. Send `proofHash` as the
64-character hexadecimal SHA-256 digest of the ASCII proof string. Preserve
the exact proof string, including letter case, and send it only when redeeming.

`name` must have 1 to 100 characters after trimming and excludes control
characters, double quotes, backslashes, dollar signs, and backticks.
`cores` is a positive integer, `memoryBytes` is a nonnegative integer, and
`operatingSystem` must contain 1 to 160 characters without control characters.
`projects` is optional and accepts up to 64 explicit project IDs, each up to
80 characters. IDs are trimmed and deduplicated case-insensitively. Omission,
`null`, and an empty array request no projects. The wildcard `*` is invalid.

| `purpose` | Credential scopes |
|---|---|
| `coding` | Standard runner scopes plus `repository.write` |
| `review` | Standard runner scopes plus `repository.read` |
| `deploy` | `runner.deploy` |

The standard runner scopes are `runner.claim`, `runner.lease`, `runner.logs`,
`runner.events`, `runner.artifacts`, and `runner.completion`. Studio derives
the scopes from `purpose` and binds the runner to the approved projects.

## Owner routes

Use an active Owner browser session and follow Studio's same-origin policy.
Send the session's `X-CSRF-Token` header on POST requests. Approval also
requires step-up in the same session through `POST /api/auth/step-up`. Verify
with an authenticator or recovery `code`, or a `passkey` assertion using
`POST /api/auth/passkeys/step-up-options`. Send `purpose` with the code or with
the passkey options: `action` is `host-enrollment.approve`, and `method`,
`path`, `query`, and `body` are those of the approval request. See the
[security overview](../../operations/security/overview.md) for the fields.
Approval consumes the verification, which admits only that request and is valid
for up to five minutes.

| Route | Request body | Success response |
|---|---|---|
| `GET /api/auth/runner-enrollment-requests` | None | `200` with a newest-first array of pending requests. Each entry contains `id`, `comparisonCode`, `name`, `purpose`, `cores`, `memoryBytes`, `operatingSystem`, `projects`, `scopes`, `requestedAt`, and `expiresAt`. |
| `POST /api/auth/runner-enrollment-requests/{id}/approve` | `{ "projects": [...] }` | `204`. The host may now redeem its request. |
| `POST /api/auth/runner-enrollment-requests/{id}/reject` | None | `204`. An active Owner session and CSRF token suffice. |

Approval requires an explicit array containing only active project IDs from
the request. The Owner can grant a subset or send `{"projects":[]}` to bind
the runner to zero projects. Approval and rejection both remove the request
from the pending list. Only redemption issues a credential.

## Lifecycle and errors

The request expires 15 minutes after creation, including after approval.
Status polling returns `200` with one of these values while the record is
retained:

| Status | Meaning |
|---|---|
| `pending` | Awaiting the Owner's decision. |
| `approved` | Ready for redemption with the original proof. |
| `rejected` | The Owner declined the request. |
| `expired` | A pending or approved request reached its deadline. |
| `used` | Redemption already issued the credential. |

The redeem response contains the bearer in `secret` and the enrolled identity
in `runnerId` (`runner_` followed by the request ID). Its `expiresAt` is the
credential expiration. The default lifetime is 30 days.
`Security:RunnerCredentialLifetimeMinutes` takes precedence when set, followed
by `Security:RunnerCredentialLifetimeDays`. Store the bearer in a protected
credential file. Redemption is single-use. If status is `used` and the
credential response was lost, the Owner can revoke the issued runner and the
host can start a fresh request.

Enrollment errors have a JSON body with `error` and `message`. Branch on the
`error` code.

| HTTP status | Error codes and conditions |
|---|---|
| `400` | Start rejects `invalid-host-name`, `invalid-purpose`, `invalid-host-facts`, `invalid-projects`, or `invalid-enrollment-proof`. Approval rejects `projects-required` for a missing or null array, `unknown-project` for an invalid or inactive ID, or `enrollment-project-widening` for a project outside the request. |
| `401` | `invalid-enrollment-proof` on redeem if the proof is malformed or fails verification. `authentication-required` for Owner routes without a human session. |
| `403` | Owner route denials include `owner-required`, `csrf-invalid` for browser mutations, and on approval `step-up-required`, or `step-up-other-action` when the verification was given for another request or other projects. |
| `404` | `enrollment-request-not-found` if the ID is unknown or its record has been pruned. |
| `409` | A decision requires `pending`, and redemption requires `approved`. When the current state differs, the code is `enrollment-request-<status>`, for example `enrollment-request-pending` on early redemption or `enrollment-request-used` on a second redemption. |
| `426` | `https-required` for HTTP on networked Studio. |
| `429` | `enrollment-queue-full` when 64 pending or approved requests already occupy the queue. |

## Standalone Task Server coding role handoff

`POST /api/v1/management/coding-role-handoffs` stages a coding attachment for
the central and LAN HTTPS setup profiles. The management route requires an
active installation Owner session with `management` scope and fresh
second-factor verification from `POST /api/v1/studio/auth/step-up` in that
session. Issuance consumes the verification in the enrolment transaction.

Send a JSON object with the following fields. All fields are required.

| Field | Accepted value |
|---|---|
| `serverUrl` | The HTTPS origin reachable from the host, with an optional port and trailing slash. User info, other paths, query strings, and fragments are invalid. |
| `runnerName` | The physical host ID, 1 to 80 ASCII letters, digits, hyphens, or underscores. The issuer fixes the role to `coding`. |
| `attachment.observedRunnerId` | The ID of an active review executor or gate runner on that physical host. The host needs a CPU and memory reservation and must be eligible for a new coding attachment. |
| `attachment.machineFingerprint` | The 64-character lowercase hexadecimal SHA-256 digest of `agent-studio/coding-role:` followed by the lowercase Linux machine ID, with no trailing newline. |
| `sshTarget` | A host alias or `user@host` up to 200 characters. Each part starts with an ASCII letter or digit and can also contain `.`, `_`, and `-`. |

The Task Server uses the same attachment issuer as
`POST /api/v1/management/host-join-tokens`. It checks the SSH host key and
verifies the machine fingerprint on the same connection before streaming the
join token over SSH stdin. The target stages it in the root-only file
`/etc/agent-host/coding-handoffs/<runnerId>.join`.

On confirmed delivery, the handler returns `201 Created` with
`Cache-Control: no-store` and `{ runnerId, enrolmentId, expiresAt }`. The
response contains only staging metadata. `runnerId` is `<runnerName>-coding`.
The dialog checks it against the selected host, and the generated controller
invocation uses that identity as `--runner-id` to find the join file. The
join file carries the same `enrolmentId`. The native installer sends it with
the local fingerprint and resume key in `attachment` when it calls
`POST /api/v1/enrolments/exchange`. `expiresAt` is the first-use deadline,
15 minutes after issuance. The coding runner credential omits the
`repositories:write` scope. Repository access uses the GitHub App broker and
provider sign-in uses the coding role's device login. Studio shows the role
as connected after it observes the runner registration.

| HTTP status | Refusal or recovery |
|---|---|
| `400` | `invalid-coding-handoff` for invalid route input such as the SSH target or fingerprint format. `invalid-request` for invalid attachment identifiers rejected by the issuer. |
| `401` / `403` | An Owner session and management access are required. The issuer returns `403 step-up-required` when the session lacks fresh verification. |
| `409` | `coding-attachment-host-mismatch` when the observed runner or its physical host is ineligible. `runner-host-mismatch` when the coding runner ID is assigned to another host. `coding-attachment-exists` when the coding identity already exists or its enrolment is pending or consumed. Resume the original operation if it has already been staged. |
| `502` | `coding-handoff-delivery-unconfirmed` when SSH staging cannot be confirmed, including a wrong machine fingerprint. An issued enrolment remains pending. Resume on the intended host if the file arrived, or correct the target and authorize again after the unused enrolment expires. |

The exchange rejects an unused expired handoff with `401 enrolment-denied`.
After a successful exchange, an interrupted setup can resume with the original
host receipt and recover the same credential. The handoff leaves the existing
host request and one-time-code workflows available. For operating instructions,
see [Attach coding to an observed Linux machine](../../operations/setup/linux-runner-host.md#attach-coding-to-an-observed-linux-machine).
