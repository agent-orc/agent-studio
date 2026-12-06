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
`POST /api/auth/passkeys/step-up-options`. Approval consumes the verification,
which is valid for up to five minutes.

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
| `403` | Owner route denials include `owner-required`, `csrf-invalid` for browser mutations, and `step-up-required` on approval. |
| `404` | `enrollment-request-not-found` if the ID is unknown or its record has been pruned. |
| `409` | A decision requires `pending`, and redemption requires `approved`. When the current state differs, the code is `enrollment-request-<status>`, for example `enrollment-request-pending` on early redemption or `enrollment-request-used` on a second redemption. |
| `426` | `https-required` for HTTP on networked Studio. |
| `429` | `enrollment-queue-full` when 64 pending or approved requests already occupy the queue. |
