# Networked Task Server

This is the reference deployment for a small, single-organization Task Server.
Do not expose the local profile or treat `X-Client-Id` as a credential.
This runbook covers the legacy networked backend. The standalone Task Server
uses a different identity contract; see
[identity-and-project-bootstrap.md](./identity-and-project-bootstrap.md).

## Topology

Caddy listens on ports 80 and 443. It serves the production Angular build and
proxies `/api`, `/hubs`, and `/healthz` to Kestrel on `127.0.0.1:5030`. Studio
therefore uses the same origin for login, API calls, and SignalR. Caddy handles
WebSocket upgrade automatically.

The reference files are:

- [`deploy/networked/Caddyfile`](../../../deploy/networked/Caddyfile)
- [`backend/appsettings.Networked.json.example`](../../../backend/appsettings.Networked.json.example)

## Install and first owner

1. Point the public DNS name at the server. Allow inbound TCP 80 and 443. Do
   not allow inbound 5030.
2. Build Angular and copy its browser output to
   `/srv/agent-studio/frontend/browser`. Run the backend as a dedicated Unix
   user with a writable Task Repository and loopback URL only.
3. Copy the networked settings example to a host-owned configuration file,
   set `AllowedHosts`, and set `ASPNETCORE_ENVIRONMENT=Production`. Keep the
   file and Task Repository readable only by the service user.

   Installation-specific backend settings live in `appsettings.Local.json` at
   the backend content root. The container deployment mounts that file at
   `/app/appsettings.Local.json`. It overrides the packaged appsettings files;
   environment variables take precedence over it. For example,
   `Security__MaxRequestBodyBytes` overrides
   `Security:MaxRequestBodyBytes` in the file. Restart the backend after
   changing a startup limit such as the Kestrel request body cap.

4. Install Caddy, copy the reference Caddyfile, and set `STUDIO_DOMAIN` and
   `ACME_EMAIL` in the Caddy service environment.
5. Validate before reload:

   ```bash
   sudo caddy validate --config /etc/caddy/Caddyfile --adapter caddyfile
   sudo systemctl reload caddy
   curl -fsS https://tasks.example.com/healthz
   ```

6. Open the HTTPS origin and create the first owner. Bootstrap fails after the
   first owner exists. In **Settings > Access**, invite people with a project
   scope and the role they need. **Admin** manages settings, operations,
   production deploys and secrets. **Developer** works on cards, runs, chat and
   documents, and deploys outside production. **Product** writes cards and
   accepts them from Human Review in assigned projects. Owner, Admin and
   Developer can also review and accept cards in their scope. **Viewer** reads within
   the assigned scope without secret values. **Approver** approves or rejects
   production releases in scope. The **Owner** retains installation recovery
   and all permissions. Admin and Owner must register a second factor before
   using Studio; Approver needs one to approve a release. Studio recommends
   one to every other invitee after acceptance.

The backend networked profile rejects cleartext application requests even if a
proxy is misconfigured. The health endpoint returns only `ok`. Debug, internal
probe, and filesystem diagnostic endpoints are not mapped.

## Project checkouts

When an Owner registers a project with a repository URL, the networked monolith
clones that URL into `repository-checkouts/<project id>` beside the Task
Repository's `projects` directory. Nobody chooses a path: neither the dialog nor
the settings has a field for it. When something else already uses that folder,
Studio takes the next free one, `<project id>-2`, and leaves the other folder
untouched. It records the checkout as `repositoryPath`, and as `rootPath`
together with a chosen subfolder, before the project is available to cards. The
backend service user needs write access to that directory. Registration does
not leave a project that can start a card without its checkout.

The dialog lists the repositories that the connected GitHub App reaches. Only an
Owner receives that list, from
[`GET /api/v1/management/github-app/repositories`](github-app.md#repositories-for-a-new-project).

For a private GitHub repository, connect the [GitHub App](github-app.md) and
let its installation cover the repository; nothing has to be prepared on the
server. Studio asks the App for a one-hour read token for exactly this
repository, clones with it, and removes the token file and revokes the token
when the clone ends. The token never appears in the URL, a command line, a log
or the checkout's `.git/config`. A repository the App does not cover, and any
repository outside GitHub, is cloned with the Git access of the backend service
user.

A failed clone rejects registration with HTTP 400 and
`code: server-checkout-required`. No project and no checkout folder remain, and
the dialog keeps the entered values. For a GitHub repository, `error` says what
to do next and `cause` names the reason:

| `cause` | Meaning | Next action |
|---|---|---|
| `app-no-access` | The connected App does not cover the repository. GitHub gives the same answer when the address is wrong. | Check the address, then add the repository at the installation settings link in the message. |
| `app-not-connected` | No App is connected and the service user's own Git access does not reach the repository. | Connect the App under **Settings > GitHub**, or give the service user Git access. |
| `repository-not-found` | GitHub confirmed that the repository does not exist. | Correct the address. |
| `github-unreachable` | GitHub did not answer. | Check the server's network and retry. |
| `app-token-refused` | GitHub or the secret store refused the App's token request. | Check the connection under **Settings > GitHub**. |

`cause` is absent when Studio cannot name the reason, and for a repository
outside GitHub.

Two refusals concern the entries under **More options** and leave nothing behind
either: `integration-branch-invalid` for the integration branch, and
`repository-subfolder-missing` when the repository has no such folder.

Deleting the project removes this managed checkout. Studio leaves checkout paths
that were supplied through the API untouched.

**Project settings > Repository** shows the path under **Server checkout** as
text with a **Copy** button. When the Owner adds or changes the repository URL of a project without a
checkout, saving it starts the server checkout. Studio uses the same access and
managed checkout location as registration, and the host's standing App tokens
are refreshed at once instead of at the next five-minute round. Progress is
shown until the checkout is registered, and a failure shows the reason and
**Try again**. A project that already has a checkout keeps it. The integration
branch setting accepts Git branch names such as
`main` or `develop`, or a blank value to follow the default branch.

`POST /api/projects` and `PUT /api/projects/{projectId}` still accept
`repositoryPath` from an Owner, for example to repair a project that was
registered before the checkout step existed. The path must name a Git checkout
that the backend service user can read and write.

The Owner-only `GET /api/projects/{projectId}/server-checkout` reports the
checkout state; `POST` starts the clone, for example as a retry after a
failure, and returns HTTP 202. Poll GET until
the state is `ready` (with the registered path) or `failed` (with an error).
Both routes also work on the local profile.

When this Studio host talks to a separate Task Server, that server holds the
App's key and issues tokens to runners only. The Studio host then clones with
the service user's own Git access, reports no `cause`, and does not start a
checkout when a URL is saved: use `POST`, or send an existing checkout as
`repositoryPath` through the API.

Use the project's repository URL as its origin and ensure the integration branch
exists on that remote. A Runner checkout on another host does not replace the
monolith checkout, which owns integration worktrees and refs.

When integration finds no usable checkout, or the integration branch is missing
from it after a fetch, it records the failure code `server-checkout-missing`.
The card then shows the checkout setup links instead of Continue (reissue),
because another coding attempt cannot create the checkout or its missing
integration base. When the base is missing, the remedy names its branch. The
card keeps the failure code even though a project without a checkout has no Git
index. Retry integration appears once the checkout and its selected integration
base are available. It merges the same reviewed delivery again, without a new
coding run or review. An Escalated card whose retry integrates returns to Human
Review for acceptance.

## Fail-closed deployment check

Run these checks from a machine with no Studio cookies. Expected status is in
the comment.

```bash
origin=https://tasks.example.com
curl -fsS "$origin/healthz"                         # 200, body: ok
curl -sS -o /dev/null -w '%{http_code}\n' "$origin/api/tasks" # 401
curl -sS -o /dev/null -w '%{http_code}\n' -X POST "$origin/api/tasks" # 401
curl -sS -o /dev/null -w '%{http_code}\n' -X POST "$origin/api/clients/register" # 404
curl -sS -o /dev/null -w '%{http_code}\n' -X POST "$origin/hubs/jobs/negotiate" # 401
curl -sSI "http://tasks.example.com/healthz" | head -n 1 # 308 redirect
curl -sSI "$origin/healthz" | grep -i strict-transport-security
```

Use browser developer tools after login to confirm the session cookie is
Secure, HttpOnly, SameSite Strict, and host-only. Confirm Angular local storage
and session storage contain no password, session token, or Runner bearer.

## Enroll a Runner

For a standalone Task Server, follow
[Attach coding to an observed Linux machine](./linux-runner-host.md#attach-coding-to-an-observed-linux-machine)
for the Studio handoff over central or LAN HTTPS.


For request and response schemas, see the
[host enrollment API](../../system/contracts/host-enrollment-api.md).

Start enrollment on the host using the account that will run the service. Set
`--purpose` to `coding`, `review`, or `deploy` and repeat `--project` for
each requested project ID:

```bash
sudo -u agent-runner -H /opt/agent-host/current/agent-host \
  --request-enrollment https://tasks.example.com --name build-02 \
  --purpose coding --project PROJ-001
```

Leave the command waiting. The Owner opens **Needs you > Host enrollment** or
**Settings > Access > Runners > Host enrollment requests**, compares the
request code with the host display, and checks the purpose, reported machine
facts, and projects. The Owner can deselect projects before approving with a
passkey or authenticator. A recovery code can also verify the approval.
Requests expire 15 minutes after they start. A rejected, expired, or used
request cannot issue a credential. The short comparison code identifies the
request. The host keeps the credential and enrollment proof in its own channel.

| Purpose | Credential scope |
|---|---|
| Coding | Standard runner scopes and `repository.write` |
| Review | Standard runner scopes and `repository.read` |
| Deploy | `runner.deploy` |

A request with no approved projects binds the service to none. The connected
GitHub App supplies short-lived repository tokens for approved coding and
review projects automatically. For deploy setup, **Execution Hosts > Add host
> Run host (deploy)** prepares a command with the requested projects.

The command validates HTTPS with the host system trust store, then writes a
private `~/.config/agent-host/runner.token` and `installation.env` (mode 0600,
directory mode 0700). Install a private CA in the host trust store before
enrollment. Copy the `RUNNER_*` entries from `installation.env` into that
service's `runner.env`, preserving the credential-file path. The enrolled
`runner_<id>` is the execution identity; `RUNNER_NAME` keeps the existing board
display name. Enrollment registers that id as a service client, so assign each
project's execution location to the enrolled id before expecting claims.
`RUNNER_CLIENT_ID` remains optional attribution only.
Set `RUNNER_ENROLLMENT_CONFIG_DIR` to an absolute path before enrollment when
the service uses a different private configuration directory; both files are
written there.

### Enroll with a one-time code

For an older host binary, the Owner can still use
**Settings > Access > Runners > New enrollment code**. Choose the service
purpose and project binding before creating the code. Keep the code in the
Owner's protected administration channel and run:

```bash
sudo -u agent-runner -H /opt/agent-host/current/agent-host \
  --enroll https://tasks.example.com '<one-time-code>'
```

The compatibility endpoint is `POST /api/auth/runner-enrollments` in a
signed-in Owner session with CSRF protection and a fresh second factor for
exactly this request ([rule](../security/overview.md)). Omitting `scopes` requests
`runner.claim runner.lease runner.logs runner.events runner.artifacts runner.completion`.
`projects` accepts project IDs or names and `*` for all. The credential
expires in 30 days by default (`Security:RunnerCredentialLifetimeDays`);
a manual code can specify `credentialExpiresAt`. Use **Edit projects** in
Access to change an existing runner's binding. For credentials issued before
binding and expiration were introduced, Access shows the existing grants and
expiry. See [Runner credential binding](../security/overview.md#runner-credential-binding-sm-9).

### Issue a credential manually

For an already enrolled runner, open its details in **Access > Runners**
and choose **New credential**. Select **Read and push to repositories** for
coding or **Read repositories** for review. Copy the credential while it is
shown, replace the contents of the service's `RUNNER_AUTH_TOKEN_FILE` with it,
and keep the file readable only by the service account. If the service uses
`RUNNER_AUTH_TOKEN` directly, move to an owner-only credential file and set
only `RUNNER_AUTH_TOKEN_FILE`. Restart that service and check its readiness
in **Execution Hosts**. Its runner ID and project bindings stay the same.
Manual issuance leaves the previous credential active until it expires or an
Owner revokes it through `DELETE /api/auth/runners/{id}/credentials/{credentialId}`
using the credential ID shown in the detail.

For API clients, see the [networked monolith repository credential errors](github-app.md#networked-monolith-api-errors)
for the distinction between a credential that fails runner authentication and
a runner credential that needs a repository grant.

### Host identity with mutual TLS (WI-7)

Use an existing SM-9 enrolment and a current bearer for the first
certificate. For a standalone Task Server, register the runner and verify
its host project policy before switching it.

1. Give the Studio or Task Server process a direct HTTPS endpoint. In
   Kestrel configuration, set `Kestrel:Endpoints:HostIdentity:Url` to the
   HTTPS address on the private runner network and configure that endpoint's
   `Certificate:Path` and `Certificate:KeyPath` for its server certificate
   and PEM private key. Preserve any other listeners by declaring those
   endpoints in Kestrel as well. If a proxy sits on the path from the host,
   configure TLS passthrough. The HTTP proxy and browser endpoint can
   continue to use their existing bearer and session flows. Add the
   listener's hostname to the server's `AllowedHosts` as needed.
2. Set `HostCertificates__AuthorityFile` on that server process to an
   absolute, canonical path outside its workspace or Task Server data
   directory. Use a private service directory. On first issuance the
   server creates its CA there with owner-only permissions and reuses it
   after restart. Include this file in the service's protected key backup.
   Configure the [WI-2 trust domain](../security/overview.md#workload-identity-issuer-wi-2)
   for Studio. Task Server can use its installation ID without a public
   address. Restart the server after changing the listener or issuer
   settings.
3. On the host service, set `RUNNER_SERVER_URL` to the direct HTTPS origin
   and `RUNNER_HOST_CERTIFICATE_FILE` to a new absolute PEM path in its
   private configuration directory, outside work and state directories.
   Choose a location the service can write, such as a private subdirectory
   of its service home. On Linux systems with generated role environment
   files, put these settings in a systemd drop-in for that role.
   Use one path per enrolled principal and server origin. Leave the bearer
   file available for this first start. The runner validates the server
   certificate with the system trust store or the configured
   `RUNNER_TLS_CERTIFICATE_SHA256` pin. For a new Studio enrollment, set the
   certificate path before running the enrollment command to include it in
   `installation.env`.
4. Start the host and verify a normal authenticated request, such as a
   host registration or heartbeat. The server's runner/principal listing
   reports `authenticationMode: certificate`. The host's PEM now contains
   its certificate and private key. Remove the bootstrap bearer from the
   host environment and filesystem once the certificate has been proven.
   Restart the host to confirm it can load the PEM and resume without the
   bearer. The host uses its certificate to renew from 12 hours. A
   separate `RUNNER_POST_MERGE_STATE_URL`, if configured, must have the
   same HTTPS origin in certificate mode.

**Revocation and recovery.** Revoke a lost host with
`DELETE /api/auth/runners/{id}` on Studio or
`POST /api/v1/management/principals/{principalId}/revoke` on Task Server.
The affected leaf and later renewal requests lose access immediately.
Revoking the bearer credential chain that issued a Studio certificate also
ends that certificate's access. For a missed renewal, stop the host, move
the expired PEM aside and configure a current enrolled bearer, or
re-enrol if the principal has been revoked. Restarting then bootstraps a
fresh key and certificate. To roll back a healthy migration, remove the
certificate-mode setting and restart with a current bearer. Replacing the
server's CA file and restarting invalidates all certificates from the
old authority, so plan to reissue each host's certificate.

See the [request, response and refusal contract](../security/overview.md#host-identity-with-mutual-tls-wi-7)
for API clients.

### Automatic credential renewal

The networked Studio deployment uses the Studio access store for roles enrolled
through Settings > Access and `/api/auth/runner-enroll`. A standalone Task Server
uses its own principal store and management rotation workflow.

Automatic renewal is on by default for expiring Studio runner credentials.
Keep `RUNNER_AUTH_TOKEN_FILE` in a private directory where the role's service
user can create and atomically replace files. Give each role its own file.
For a container, mount that directory read-write so the replacement survives a
restart. Keep the HTTPS origin and enrolled runner ID already in the role's
environment.

Studio opens renewal for the final third of the credential's lifetime, so a
30-day credential becomes eligible after 20 days. The host stages a private
successor in the credential directory and sends its verifier to Studio using
the current credential. After Studio registers it, the host atomically replaces
the live file. Its next request proves the successor and ends the predecessor.
The successor keeps the same runner ID, scopes and project binding and starts a
new lifetime at proof. The overlap ends at proof or at the predecessor's
original expiry, whichever comes first. A restart before proof resumes the
same staged successor. A role that misses the expiry needs another enrollment
code.

In Settings > Access, open an enrolled role and use **Turn automatic renewal
off** to keep manual rotation for that role. The same setting is available
through the [per-runner renewal API](#per-runner-renewal-api). To disable new
renewals for the installation, set
`Security__RunnerCredentialRenewalEnabled=false` on the Studio API. With the
networked Compose deployment, set
`STUDIO_RUNNER_CREDENTIAL_RENEWAL_ENABLED=false` in the deployment environment
and apply it with the usual server rollout. A successor already registered can
finish proving. Revoke the role to end it and every credential in its chain
immediately.

The runner detail and Settings > Credentials show the current expiry, the
last proved renewal and the next renewal window. They also show when a renewal
started failing and why. Studio records a refusal if it receives a renewal
request from a superseded credential, and shows the latest refusal on both
surfaces. Healthy automatic renewal suppresses expiry reminders. For an
unreachable host, Studio reports a missing proof after a grace period of one
tenth of the renewal window, capped at 15 minutes.

For roles already enrolled, deploy Studio first and update the host agents
before their current credentials expire. A live, expiring credential in a
writable file adopts renewal without a new code or token exchange by the
owner. A pre-expiry-policy credential with no end date still needs a one-time
manual rotation to adopt the finite lifetime.

#### Per-runner renewal API

Send `PUT /api/auth/runners/{id}/renewal` from an authenticated same-origin
client using the Studio Owner session cookie and its matching `X-CSRF-Token`
header. Use the runner identity `id` from `GET /api/auth/runners`. Turning
renewal on needs a fresh second factor for exactly this request; turning it off
needs none.

```http
PUT /api/auth/runners/{id}/renewal
Content-Type: application/json

{"enabled": false}
```

Use `false` to turn automatic renewal off for the role and `true` to turn it
back on. The API returns `200 OK` with the updated runner record in the same
shape as an entry in `GET /api/auth/runners`. `renewal.runnerEnabled` is the
saved per-runner setting, `renewal.installationEnabled` is the installation
setting, and `renewal.enabled` is the effective setting for the current
credential. If the installation switch is off, saving `true` for a role
leaves its effective setting off.

A missing or null `enabled` returns `400` with `renewal-policy-required`.
Unknown, revoked, retired, or non-runner IDs return `404` with
`runner-not-found`.

### Migrate a host from the local profile

To migrate a host from the local profile, stop only its daemon and have the
owner issue a code for its existing display name. Choose the role and repository
access described above, enroll on that host, switch `RUNNER_SERVER_URL` to the
installation's HTTPS origin, and restart. Verify
`GET /api/auth/runner` and a claim or idle claim response with the new bearer,
then remove the reverse SSH tunnel and its keeper. Repeat separately for every
Review and Gate service identity. The tunnel is supported only by the `local`
profile; a `networked` installation returns 426 on its cleartext loopback URL.

Enroll the engine separately with only `orchestration.write`, save its token in
`ENGINE_CREDENTIAL_FILE`, and set `ENGINE_CLIENT_ID` to its enrolled `engine_<id>`.
Set `ENGINE_SERVER_URL` to the same HTTPS origin in the engine Compose environment.
The engine container must trust the installation's issuing CA.

After building the backend, run
`deploy/compose/networked-runner-smoke/run.sh` for an isolated HTTPS Compose
smoke. The smoke uses Node.js to allocate its loopback ports. It starts
a temporary networked monolith and Caddy edge, enrolls a
fixture runner, and exercises lease acquisition and completion for a fake card.

## Runner secret rotation rehearsal

Both runbooks below are executable, not just prose. Rehearse them with
[`deploy/networked/rehearse-runbooks.sh`](../../../deploy/networked/rehearse-runbooks.sh),
which writes a secret-free evidence log, and see
[runbook-rehearsal-evidence.md](../security/runbook-rehearsal-evidence.md) for a
captured run. The fail-closed invariants are additionally pinned by
`RunbookRehearsalTests` (rotation + certificate) and `RealTlsTransportTests`
(real HTTPS Runner credential) in `backend.Tests`.

```bash
# Live rotation workflow (owner session required); one-time secrets are never logged.
STUDIO_COOKIE=... STUDIO_CSRF=... STUDIO_SECOND_FACTOR=... deploy/networked/rehearse-runbooks.sh rotate https://tasks.example.com runner_<id>
```

Rotation is deliberately overlapping and should be rehearsed before the first
incident. Rotate each runner before its credential's 30-day end: Settings >
Access marks a credential that ends within 14 days, and the host logs a warning
once a day in its last 7 days. The new credential starts its own 30 days.

1. Owner confirms with a second factor and creates a credential with `POST
   /api/auth/runners/{runnerId}/credentials`. Record its id and capture its
   secret once.
2. Write the new secret to a new protected credential file, atomically replace
   `runner-auth-token`, restart the Runner, and wait for its new credential's
   `lastUsedAt` to appear in `GET /api/auth/runners`.
3. Revoke only the old credential with `DELETE
   /api/auth/runners/{runnerId}/credentials/{oldCredentialId}`.
4. Prove an old-secret request returns 401 and the new daemon still claims and
   heartbeats. Record date, operator, Runner id, old credential id, new
   credential id, and result. Never record either secret.
5. For host loss, revoke the whole Runner identity and its repository deploy
   keys. Do not wait for credential expiry.

## Certificate renewal rehearsal

Caddy renews ACME certificates automatically. Exercise the operational path at
initial deployment and quarterly. The self-contained self-test needs no
production certificate and no network — it issues a self-signed cert, simulates
renewal, and asserts the invariants (serial rotates, expiry extends, cert parses,
21-day alert threshold); the live check reads the deployed certificate:

```bash
deploy/networked/rehearse-runbooks.sh cert-selftest            # self-contained evidence
deploy/networked/rehearse-runbooks.sh cert-check tasks.example.com  # live certificate

sudo caddy validate --config /etc/caddy/Caddyfile --adapter caddyfile
sudo systemctl reload caddy
sudo journalctl -u caddy --since '15 minutes ago' --no-pager
openssl s_client -connect tasks.example.com:443 -servername tasks.example.com </dev/null 2>/dev/null \
  | openssl x509 -noout -issuer -subject -dates
```

Temporarily block outbound ACME traffic in a staging deployment, confirm Caddy
continues serving the existing certificate, restore traffic, and confirm the
next renewal attempt succeeds. Record the certificate serial, old and new
expiry, reload validation, simulated failure, recovery time, and operator. Do
not force production renewal by deleting Caddy storage.

Alert before 21 days remaining. Back up Caddy storage with the same protection
as other private key material. A renewal failure does not justify bypassing TLS.

## Limits and recovery

- Caddy and Kestrel both cap request bodies at 25 MiB. Raise both together only
  with an artifact-specific need and a regression test.
- Trust forwarded headers only from the local proxy hop. Never publish Kestrel
  directly.
- Back up `<TaskRepository>/.security` with the Task Repository. It contains
  hashes and audit, not plaintext credentials, but still requires confidential
  handling.
- If security state is unreadable, the server fails security operations rather
  than silently opening bootstrap or accepting an identity.
