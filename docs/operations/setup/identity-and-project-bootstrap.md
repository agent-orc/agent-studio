# Identity and Project Bootstrap (standalone Task Server)

This page is the I05 contract from the
[deployment story Dossier](../deployment-story/index.html) (D5, option A:
one installer-owned bootstrap feeding server-owned human, principal and
project records). It applies to the standalone Task Server plane
(`/api/v1`), which is the selected owner for the installed profile. The
legacy networked backend keeps its own runbook in
[networked-task-server.md](./networked-task-server.md); its cookies, `enr.*`
codes and `/api/auth/*` routes are a different contract and do not work
against the standalone Studio BFF.
The legacy monolith `/api/auth/bootstrap` profile does not issue an installation
recovery code. The `recoveryCode` below belongs only to the standalone Task
Server profile.

`X-Client-Id` and `X-Actor-Id` are attribution hints only. They never
authenticate anything and are ignored by every route on this page.

## Identities

| Identity | Created by | Credential | Revoked by |
|---|---|---|---|
| Installation | First store start | `installationId` (`ins_*`, public) | Never; migration preserves it |
| Owner | First login with the installer code | Password, one installation recovery code (`rcv_*`), and a registered second factor | Recovery replaces the password and installation recovery code |
| Admin / Product / Viewer | Owner (`POST /api/v1/studio/auth/invitations`) | One-time link and password; Admin also registers a second factor, while Product and Viewer are prompted to add one | Owner |
| Studio edge, engine, each runner host | One-time enrolment (`enr_*`) or Compose bootstrap file | Principal bearer (`ats_*`) in a restricted host file | `POST /api/v1/management/principals/{id}/revoke` |

Every one-time secret is shown once and stored only as a SHA-256 hash.
The browser never receives an `ats_*` bearer: the Studio BFF keeps its own
bearer in-process and relays only the human session cookie.

The role names in **Settings > Access** describe what people can do: **Owner**
holds installation recovery and every permission; **Admin** manages settings,
operations, production deploys and secrets; **Developer** works on cards, runs,
chat and documents and deploys outside production; **Product** writes cards and
accepts them from Human Review in assigned projects (Owner, Admin and Developer
can also review and accept cards in their scope); **Viewer** reads within
scope without secret values; **Approver** approves or rejects production
releases in scope after setting up a second factor. The standalone Task Server invitation API currently accepts
Admin (`operator`), Product (`contributor`) and Viewer (`viewer`). Developer and
Approver are Settings > Access roles on the networked backend, not standalone
invitation roles.

An owner invites a user with a role and an explicit project ID list. The
response returns a relative `signInLink`; send that link through the chosen
channel without putting a password in the message. The link expires after
24 hours and is consumed when the recipient sets a password through
`POST /api/v1/studio/auth/invite/accept`. The landing page previews the
inviter, role and projects from the token. Admin must add a second factor
before entering Studio; Product and Viewer see a one-time recommendation.
Product can work only in assigned projects. To grant production
approval for one of those projects, the owner uses
`PUT /api/v1/studio/auth/users/{userId}/projects/{projectId}/production-approval`
with `{ "approved": true }`; revocation uses `false`. This grant does not
provide host, credential, merge, or promotion access.

For a signed-in user, `GET /api/v1/studio/auth/status` returns two boolean
fields. `user.hasPasskey` reports whether the account has a registered passkey.
`user.hasFactor` reports whether it has an enrolled authenticator or a passkey.
If `POST /api/v1/studio/auth/step-up` receives an authenticator code from an
already accepted time step within the matching window, it returns HTTP 401
with `code` set to `totp-already-used`. Retry with the next authenticator code
or an unused recovery code.

## First owner

1. The installer creates `owner_bootstrap_code` beside the service
   credentials (`scripts/compose-secret-bootstrap.sh`, mode 600) and the Task
   Server reads it through `OWNER_BOOTSTRAP_CODE_FILE`.
   The native Linux installer creates the same code at
   `<orchestrator-config-root>/owner_bootstrap_code` (by default,
   `/etc/agent-orchestrator/owner_bootstrap_code`) with owner and service
   read access, and keeps it across reinstallations.
   Native Windows stores `owner-bootstrap.code` in
   `%ProgramData%\AgentOrchestrator` with restricted host permissions.
2. While no owner exists the server arms that code. Read it over the
   administration channel only. For Compose, use
   `docker compose exec task-server cat /run/agent-studio-secrets/owner_bootstrap_code`
   (`task-server-dev` for the source-built stack).
   On a native Linux host, read the file directly as the installation
   administrator. Do not paste it into task text or logs.
3. Sign in through the Studio edge and call
   `POST /api/v1/studio/auth/bootstrap` with `username`, `password` and
   `bootstrapCode`. The response carries the session and the owner's
   `recoveryCode`. Store the recovery code offline; it is the recovery custody
   for this installation.
4. The new owner session can only set up a second factor. Add an authenticator
   with `/api/v1/studio/auth/totp/start` and `/totp/confirm`, or register a
   WebAuthn passkey in Studio. Store the one-use factor recovery codes outside
   the browser. They are separate from the installation recovery code. Owner
   and operator sign-in require a registered factor; every step-up requires one
   regardless of role. A new operator accepts an invitation in the same
   limited setup session.

An authenticator code is accepted once. Sign-in and step-up require a code
from a later 30-second step than the last accepted code, including the
enrollment confirmation. A reused code counts as a failed sign-in.

The networked backend has a separate IAM role model: **Owner, Admin,
Developer, Approver, and Viewer** must register a factor because their permissions
include run operation, deployment or approval, secrets, or access. Viewer holds
`secrets.read` for metadata. **Product (Contributor)** may enroll voluntarily. The networked policy is
described in the [security overview](../security/overview.md#rights-model-role-bindings-per-scope-ip-8).

Studio lists each user's active sessions with device, address, creation time,
and last use. A user can revoke one or all other sessions; the Owner can revoke
sessions for any user. Existing live Studio event connections close within
15 seconds after revocation. A signed-in browser shows a notice when it sees a
newer session. Idle sessions expire after 8 hours and all sessions after 7
days. Failed sign-ins use a 10-attempt client lockout, a 20-attempt username
budget, and a 15-minute window.

Closure rules:

- After the owner exists, bootstrap returns `409 studio-already-bootstrapped`
  and the armed code is deleted.
- Re-running the installer never creates a new owner. A different code file is
  ignored while the original code is still armed (interrupted setup); the
  server logs the mismatch and keeps the original. Restore the original file to
  finish first login.
- Only a loopback `AUTH=none` development store accepts bootstrap without a code.

`GET /api/v1/installation` is unauthenticated and reports `installationId`,
`ownerBootstrapped` and `ownerBootstrapArmed`. It shows no secrets.

## Recovery

`POST /api/v1/studio/auth/recover` takes `username`, `recoveryCode` and
`newPassword`. It replaces the password, revokes every session for the user,
consumes the code and returns a new one once. `POST
/api/v1/studio/auth/recovery-code` reissues it explicitly after
password confirmation. Nothing rotates it implicitly.

## Enrol a host principal

In Studio Settings, the first-run checklist can issue a one-time host join file.
Download `join.token`, transfer it to the Linux host with owner-only permissions,
then run the displayed `agent-studio-setup --mode agent-host --join-token-file`
command. The file contains a single-use enrolment code and no management bearer.
The installer exchanges it for the host's bound runner credential. A new token
must be issued if the file expires or is spent.

Choose the coding role to let the host read and push repositories. Choose the
review role to grant read access. The GitHub App supplies short-lived repository
tokens automatically.

An owner session is required. Operators and viewers receive
`403 owner-role-required`. An edge bearer without a session receives `401`.

Coding enrolment requires a passkey or authenticator step-up on the same
Task Server session within five minutes. Use `POST /api/v1/studio/auth/step-up`
and then issue the code. Each successful coding grant consumes that proof.
This applies to coding join issuance, direct grants of coding scopes and
additions or replacements of coding assignments in the host ledger.

For terminal issuance, follow the [join-token CLI authentication prerequisites](./multi-machine.md#join-token-cli-authentication).

```http
POST /api/v1/management/enrolments
{"principalId":"runner:build-02","kind":"runner","runnerId":"build-02","hostId":"build-02","role":"coding","timeToLiveSeconds":900}
```

Copy only `enrolmentCode` into a mode-600 file on the target host over SSH.
Then, on that host:

```bash
scripts/enrol-host-principal.sh https://tasks.example.com <installationId> \
    /etc/agent-runner/enrolment-code /etc/agent-runner/runner-auth-token
```

The script accepts HTTPS origins or exact loopback HTTP origins
(`localhost`, `127.0.0.1`, `[::1]`), refuses to join an
installation other than the one named, never prints either secret, writes the
credential mode 600 and deletes the spent code. Set
`RUNNER_AUTH_TOKEN_FILE` to the credential file.

The credential is staged beside the target and installed with an exclusive
link, so an existing credential is never replaced. If a credential file
appears while the exchange runs, or the link otherwise fails, the script exits 7, keeps the spent code
file, and leaves the issued credential in a mode-600
`.enrol-credential.*` file in the same directory. Install that file or revoke
the principal explicitly. A response without a principal or credential exits 6
and installs nothing.

Denials are one generic `401 enrolment-denied`; the audit log records the
precise reason (unknown, consumed, revoked, expired, installation mismatch,
principal exists). A consumed code therefore exposes a stolen replay.
Issuing a new code for the same principal withdraws the earlier unused one.
A coding code carries the installation, runner and host binding server-side.
Run on the host whose configured Task Server registration host ID matches
`hostId`. The host ID is a logical name. Transfer the file through the owner's
trusted administration channel.

After a fresh step-up, the owner can reissue a code for the same runner, host
and role to resume an interrupted install. To give an existing coding runner
write access, follow the same process with `"repositoryWrite": true` for the
same active runner principal and runner ID. Redeem the replacement code into a
new owner-only credential file. Redemption revokes the previous credential, so
install the new file and restart the runner service before it resumes work.
An enrolment for a revoked principal or one with a mismatched identity is
rejected with `409 principal-exists`.

Routine same-scope rotation uses `/management/principals/{id}/rotate`.
Pending coding codes minted before this step-up requirement must be reissued.

## Loss of a host

Revoke that host's principal. Other hosts keep working. Enrol the replacement
with a new runner id; a runner id is never reused by another principal.
Revoke the lost host's repository deploy keys separately.

## Register a project

Owner session required:

```bash
POST /api/v1/projects/registrations
{"projectId":"prj-alpha","workspaceId":"...","name":"Alpha","taskKeyPrefix":"ALPHA",
 "repositoryUrl":"https://github.com/org/alpha.git","integrationRef":"develop",
 "releaseRef":"main","deliveryPolicy":"reviewed-publication"}
```

- The project id is stable and required.
- The repository URL is canonicalized (`https://`, `ssh://git@` or
  `git@host:path`). Embedded credentials, query, fragment, `http://`,
  `file://` and local paths are rejected.
- One repository belongs to one project (`409 repository-owned-by-other-project`).
- Deleting a project (`DELETE /api/v1/studio/projects/{projectId}`, allowed only
  without tasks) removes its registration and every host receipt. A later
  registration of the same id starts unproven.
- An identical repeat returns `200`; the check includes the stored workspace,
  project name and task key prefix as well as the repository fields. Any
  differing value is `409 project-repository-registered`, never an implicit
  change. The same metadata check applies when the project already exists but
  has no repository registration; a rejected request leaves it unregistered.

## Prove the repository from the host

For a GitHub repository, the first-run checklist can send a token to the selected
runner once or ask that runner to generate a deploy key. Copy the public key to
GitHub with write access, then select **Verify read and write**. The runner
fetches the registered origin, pushes a temporary ref, removes it, and reports
only the read/write verdict. The runner also reports a project receipt to the
Task Server. Tokens are kept in owner-only host files and supplied through a
repository-scoped Git helper, so clone URLs and status responses remain
credential-free. Private keys also stay on the execution host; Studio receives
neither secret after setup. Deploy-key verification and project Git operations
select the private key only for the registered repository, using a direct SSH URL.
The runner keeps the recorded origin URL for comparison and receipts. It does not
write a global Git URL rewrite or the runner's SSH configuration, which may be
mounted read-only in Docker.
On a local install, verification first clones the registered URL when the
project has no checkout. The backend persists the checkout path and sets its
repository-local SSH command for a deploy key, or includes the scoped token
helper there. The local read/write probe runs in a temporary Git repository
with clean URL configuration and the explicit registered transport, so a URL
rewrite in the checkout cannot verify a different repository.
Device login for Codex or Claude runs inside the selected runner process of the
host, including Compose containers, and Studio shows only the
provider's verification URL and a code when the provider supplies one. The
checklist uses the same device-login service as the Access and Execution Hosts
actions ([runner domain](../../system/domains/runner.md#host-owned-provider-device-login)).

```bash
scripts/probe-project-repository.sh https://tasks.example.com build-02 prj-alpha \
    /etc/agent-runner/runner-auth-token
```

The script applies the same Task Server origin check before reading the bearer.
It stops before probing if the credential file is missing or empty, or if the
registration lacks a repository URL or integration ref.
It runs `git ls-remote` for the integration ref and a dry-run push
against the **registered** origin, then posts the receipt to
`POST /api/v1/runners/{runnerId}/project-probes/{projectId}`. The verdict is
`admitted` only if the observed fetch and push URLs equal the registered origin
and both succeed. The review daemon fetches the registered origin and receives
an `admitted-read` verdict. That receipt admits read access for review only.
A probe that passed through a runner fallback remote
(`runner.env.template` fallback Git URLs) is stored as
`fallback-remote-only`, not admitted. Fallback remotes are diagnostic only.
Claim admission for a registered project reads the selected runner's latest
receipt. Coding requires an admitted write receipt less than ten minutes old. A successful
probe from another runner does not admit this host. Re-probe after a repository
or credential change; the latest result replaces the earlier receipt. Legacy
projects without a registration retain their existing placement behavior.

### Repository status API

`GET /api/v1/projects/{projectId}/repository` requires `tasks:read` and returns
HTTP 404 when the project has no repository registration. A successful response
includes `registration`, the latest receipt per runner in `probes`, and these
fields for evaluating first-run readiness.

| Field | Meaning |
| --- | --- |
| `codingPlacement` | The project placement object, or `null` when the project has no explicit placement. Match the coding runner against `requiredCapabilities` and `pinnedRunnerId` when a pin is set. The object also includes `projectId`, `maxParallelism`, `version`, and `updatedAt`. |
| `reviewProviders` | The distinct provider keys used by agent commands in the project review plan. Each command uses its selected route's `cliType`, then its configured `cliType`, then `fileName` as a fallback. `null` means no plan exists. An empty array means a plan exists and requires no provider login. The checklist still requires a review runner for `reviewed-publication` when there is no plan. |
| `requireDifferentHostFailureDomain` | When `true`, the review runner must be in a different host failure domain from the coding runner. Defaults to `false` when there is no review plan or the plan omits the setting. |
| `requireHostProjectPolicy` | When `true`, each candidate host needs a project policy that allows this project. When `false`, a host may lack a policy, and any configured policy still applies. |

The checklist requires fresh, ready CLI execution and provider authentication
capabilities for its selected coding provider. It reevaluates required
capabilities when their advertised freshness windows expire. Task Server
includes active host-wide provider blocks as provider keys in
`providerAuthorizationVetoes` on each runner snapshot from
`GET /api/v1/management/remote-hosts`. A rejection on a sibling runner can block
the provider even when the selected runner reports ready.

## Upstream failure

The Studio BFF holds no task store. If the Task Server is unreachable it
returns `502 task-server-unavailable` and writes nothing locally. An upstream
HTTP timeout has the same result. `TaskServer:RequestTimeoutSeconds` sets the
edge's upstream timeout (default 100 seconds, clamped to 1 through 600 seconds).

## Known limits

The standalone first-run GitHub action covers GitHub origins. Other Git hosts
continue to use host-managed credentials and the repository probe script.
