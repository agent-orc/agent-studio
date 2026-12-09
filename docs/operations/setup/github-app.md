# GitHub App

One GitHub App gives every host short-lived tokens, so nobody creates, copies or
renews personal access tokens. Connect it under **Settings > GitHub**.

## What you get

| Who | What it holds | Lifetime |
|---|---|---|
| Studio or Task Server | The App's private key and client secret, in the secret provider or the encrypted root store | Until rotated |
| Studio host Git | A write token per registered repository, in a protected file outside the workspace repository | One hour |
| Coding and integration hosts | A write token per registered repository | One hour |
| Review hosts | A read token per registered repository | One hour |

A host asks again every five minutes and receives a token with at least 25
minutes left. Tokens are limited to one repository and to `contents`, `metadata`
and, for write tokens, `workflows`. Without `workflows`, a delivery that touches
`.github/workflows` cannot be pushed.

The gate needs no token: it receives its source as a bundle.

## Connect

1. Open **Settings > GitHub** and choose **Connect GitHub**.
2. GitHub shows the App it will create. Confirm it; the private key goes straight
   into the secret store. Leave **Installable on other accounts** on when your
   repositories live under more than one account: a private App can only be
   installed on the account that owns it.
3. Choose the accounts and repositories. To add one later, use **Add repositories
   or an account**.
4. Authorize the App with your GitHub account. This proves the installation is
   really yours, because the address GitHub redirects to could be called by
   anyone with a forged installation number. The user token this produces is
   revoked immediately.

Tokens are only ever issued for an installation confirmed this way, so somebody
else installing a public App gains nothing.

**Use an App that already exists** takes the App ID, client ID, client secret and
private key instead of step 2. Set the App's callback URL and setup URL to this
Studio's `/github-app/callback`.

A Studio that moves to another address needs the new address added to the App's
callback URLs on GitHub.

## Give a host access in the local profile

The local profile has no sign-in, and the hosts reach its API through their SSH
tunnels. A key therefore cannot be issued over that API. On the Studio machine:

```sh
scripts/github-app-host-key.sh issue <workspace-repository> <runner-id> write > key
```

Use `read` for a review host. Copy the key to a file only the host's service user
can read, name that file in `RUNNER_REPOSITORY_KEY_FILE`, and restart the host
service. The Studio stores only the key's SHA-256 under
`.security/github-app/host-keys/`. To revoke a host, run `revoke`; it loses its
tokens at its next sync.

The local `POST /api/v1/runners/{runnerId}/repository-credentials` endpoint
returns these errors in its JSON `error` field:

| HTTP status and code | Meaning |
|---|---|
| `401 host-key-required` | The request lacks a valid key for this runner. |
| `403 host-key-write-access-denied` | A valid read key requested write access. This replaces `write-access-denied` in the local profile. |

The `host-key-required` response also includes `appConnected`, which describes
the server's App connection. A local runner with `RUNNER_REPOSITORY_KEY_FILE`
configured reports itself as unready if the server rejects its key. Hosts that
use their own Git credentials can keep working when the App serves other hosts.
A read key refusal for a coding host also blocks readiness, including when an
older local server returns `write-access-denied`. Follow the installation steps
above to install a key with the required access.

## Give a host access in a networked profile

Hosts present their service credential, so no key is needed.

- Task Server: enrolment decides. A host-join token with the role `coding` grants
  the scope `repositories:write`, one with the role `review` does not, and
  `POST /api/v1/management/enrolments` takes `repositoryWrite` directly. Every Runner
  principal may read. To grant write access to an existing coding host, follow
  the [standalone host enrolment procedure](identity-and-project-bootstrap.md#enrol-a-host-principal)
  with the same principal and runner IDs and install the new credential.
- Monolith: [start enrollment on the host](networked-task-server.md#enroll-a-runner)
  with purpose `coding` (`repository.write`) or `review` (`repository.read`).
  Request each project explicitly. The Owner can narrow the list in Access
  before approving with a second factor. The GitHub App issues short-lived
  repository tokens automatically. Use **New credential** in the runner's
  details to rotate the credential of an existing runner.

One-box Compose creates the Task Server's wrapping key on first start. The
owner can choose **Connect GitHub** without supplying a secret. The key is
`attempt_wrap_key` on the persistent `secrets` volume, readable by the Task
Server at `/run/agent-studio-secrets/attempt_wrap_key`. Bootstrap reuses it.
Keep a protected backup of that key separately from the encrypted `store` volume.

For a separately configured Task Server, set `TaskServer:AttemptCredentialWrappingKeyFile`
to a file containing a base64-encoded 32-byte key. On Linux, restrict the file
to the service account (mode 0600). If registration reports that the store is
unavailable, check that the service can read the key and write the root store.
When recovering existing encrypted records, restore the matching key and store.

Generated project onboarding checks the adopted App installation before
registering the repository. Upgrade the Task Server first in a networked
deployment. [Provisioning coverage API and rollout order](../../system/domains/tasks.md#task-server-provisioning-coverage).

### Networked monolith API errors

For `POST /api/v1/runners/{runnerId}/repository-credentials`, the networked
monolith distinguishes authentication from repository permissions in the JSON
`error` field:

| HTTP status and code | Meaning |
|---|---|
| `401 runner-authentication-required` | The endpoint could not authenticate a runner credential bound to the runner ID in the URL. |
| `403 repository-access-required` | The authenticated runner's credential has neither `repository.read` nor `repository.write`. |
| `403 write-access-denied` | The authenticated runner has only `repository.read` and requested write access. |

Clients that previously handled `401 host-key-required` from this endpoint in
the networked profile should handle `401 runner-authentication-required` for
runner authentication failures at the endpoint and `403 repository-access-required`
for credentials that need a repository grant. In the latter case, issue and
install a new credential with the role's required access.

## Keep the tunnels out of the operator's routes

The local profile has no sign-in, and a host's SSH tunnel makes its API reachable
from that host. Give the browser path a port of its own:

```sh
export OPERATOR_PORT=5032   # in the launcher that starts the Studio
```

`api.sh` then also listens on that port, and the frontend proxy must use it. Point
tunnels at the ordinary port, and do not forward the frontend through a tunnel.

On the ordinary port a write then passes only when it is what a host does anyway:
the Runner service routes, registering a client, redeeming a one-time enrollment
code, and the Task API's card operations with start, stop and continue. Everything
else answers only on the operator port, including this page, this installation's
access, its secrets, project settings and the project URL commands that run on this
machine. The refusal is `operator-listener-required`, logged once per route.

Your own scripts that change those things need the operator port as well, and so
does the update service, which sets the runner mode: start it with
`ATP_BACKEND_URL=http://127.0.0.1:<operator port>`. A promotion on a host reaches
only the ordinary port, so its branch reclaim is refused and the periodic sweep does
that work. A website that rebinds its name to this machine is refused every write
on every port by its `Origin`.

## See what exists

**Settings > Credentials** lists the App, the repositories it covers, each host's key
and tokens, the secret store's items, enrolled service identities, and the logins and
Git access the hosts report. It shows metadata only, and on an installation without a
Task Server the operator port answers it, like this page.

## Repository visibility

**Settings > GitHub > Repositories** shows, per repository, the visibility GitHub
reports: `Private`, `Public`, or `-` while no adopted installation lists it. The
host reads each adopted installation's repository list with a token that may read
metadata only, is never handed out and is revoked at once; it asks again at most
every ten minutes and when the page is refreshed.

Review plans follow that answer (AGT-3408). A repository GitHub reports as private
is reviewed as private whatever its project setting says, so nobody has to mark it
by hand. An explicit `private` project setting still wins over a public report, and
a repository no installation lists keeps its project setting (unset is public).
When GitHub cannot be asked, the last answer stays, so an outage never turns a
private repository public.

## How Git finds the token

Tokens live in a `git credential-store` file: `github-app/<role>/git-credentials`
under the host's state directory, or `AgentStudio/github-app/git-credentials` under the
application data folder of the Studio host. Each role has its own folder, so a coding
and a review role on one state directory keep their own access level. A second
process with the same role on one state directory refuses to start; give it its own
`RUNNER_STATE_DIR`. The shared files of older releases are removed on the first renewal. Beside it lies a generated Git config
with one `[credential]` section per covered repository, which every platform Git
process includes.

A repository the App does not reach matches no section, so everything the host
configured for it keeps working untouched. A covered repository uses only the
token store, through a helper that only answers `get`: Git hands a used credential
to all helpers afterwards, so a storing helper would copy a one-hour token into a
long-lived store. A process that isolates its Git configuration, such as a proof of
one specific token, is left alone.

Review workspaces use a cleared environment and select their credential
themselves; they read the same tokens from `github-app/review/review-credentials`. A
review host that holds a token for the subject's repository fetches with it even
when the plan calls the repository public, so a wrong setting costs nothing; the
token still reaches only the clone and fetch processes.

Coding CLIs do not get the settings, the host key's path or the token files' path.
This is not a boundary against a determined agent: a CLI runs under the same
operating-system user as the host service, so it could find the files, exactly as
it could read `~/.git-credentials` before. Tokens at least expire within the hour.
Running CLIs under their own user is the real fix and is still open.

A scheduled coverage or post-merge run shares the tokens when its unit sets
`RUNNER_STATE_DIR`. It reads the folder of `RUNNER_ROLE`, or of `coding` when the unit
sets none.

A push the remote refuses for authorization asks the server for fresh tokens at once
and pushes again, up to four times within two minutes, before the run escalates the
retained worktree. The card's next round on the same host continues from that
worktree. Every renewal that changes the files gives the host a new credential
generation, and a failed project delivery preflight is run again as soon as the host
reports one.

## Moving away from personal tokens

Existing credentials keep working: a repository the App does not reach falls back
to what the host had configured. The settings page lists which repositories are
covered. Once all are, remove the old entries from `~/.git-credentials` and
`RUNNER_REVIEW_GIT_CREDENTIALS_FILE` on the hosts, and revoke the tokens on GitHub.
A remote rewritten to SSH, such as by a deploy key's `url.*.insteadOf`, keeps using
that key until you remove the rewrite.

Check repository rules before relying on the App for protected branches: a ruleset
that names people or teams in its bypass list needs the App added as well.

## Problems

| Symptom | Meaning |
|---|---|
| Repository shows **App not installed** | Add it with **Add repositories or an account**. |
| Repository shows **Needs confirmation** | Choose **Confirm installations**. |
| Host log names `RUNNER_REPOSITORY_KEY_FILE` | In the local profile, check that the host has a valid key with the required access. |
| Host log says the runner credential has no repository access or has read-only access | Use the enrollment or issuance procedure above for your installation. |
| No hosts listed | The list is kept in memory; it fills again within five minutes of a restart. |
| The private key reads as revoked | It was revoked in **Settings > Secrets**. Reconnect with a new key. |
| `operator-listener-required` | The request did not come through the browser path. Use the page on the Studio machine. |

## GitHub operation receipts

The owner's **Credentials → GitHub operations** view lists the installation's
GitHub callers. App coverage is listed independently for the fetch and push
repositories and for each broker. Coverage describes the broker's latest
repository information. It does not establish the transport, effective role
binding, or credential that completed an operation.

Record one metadata receipt per host or container and checkout or job using the
owner-authenticated `PUT /api/v1/management/credential-inventory/github-receipt`
endpoint. Use the caller ID returned by the Credentials inventory GET, and
stable metadata aliases for the host, slot, checkout owner, role, and binding.
Use a separate slot for each job, checkout, or independent credential copy.
An observation identifies the current binding. Each read or write proof has
its own success time, receipt ID and credential reference. Leave unknown
targets and missing proofs null. For an intentionally unused or disabled
instance, use `unused` or `disabled` with the ID of an owner record documenting
the observed state.

Use `https`, `ssh`, `api` or `ghcr` as transport and
`github.com/owner/repository` in lowercase as the repository identity. Record
a GitHub numeric grant ID, a UUID assigned in the owner's receipt inventory,
or a public SSH SHA-256 fingerprint. Reuse the same UUID or fingerprint across
copies of the same grant, and retain the owner receipt behind each binding.
Use `anonymous` or `unknown` with no credential identifier when appropriate.
The API accepts no credential values, URLs with credentials, raw configuration,
or command output.

Task Server also records acknowledged ref updates for workspace export and
result-ref garbage collection. These show the GitHub destination and time.
The owner receipt identifies the effective App installation. A
workspace export receipt requires commits published and the resulting remote
commit ID. Use an export with pending changes, verify the destination branch
advanced to the expected commit, then record the effective grant from owner
records. A status check with zero commits ahead does not establish a write.
Task Server reserves a journal before running Git. If it cannot reserve the
journal, it leaves the commits queued for a later push. After Git acknowledges
an update, Task Server flushes the observation to the journal before reporting
success. A restart replays the observation until the inventory transaction
commits. If writing to the reserved journal fails, Task Server tries SQLite
directly and holds the observation for retry if that write fails too. If a
push ends before Task Server can record its acknowledgement, verify the
remote commit and grant through the owner receipt workflow.

## Task Server workspace and result-ref writes

Use the App connected on the Task Server and adopt an installation with the
workspace repository selected. Set
`TaskServer:WorkspaceRepositoryUrl` to its canonical GitHub HTTPS URL.
The [checkout procedure](../workspace-repository-lifecycle.md#bootstrap-and-recover-the-export-checkout)
uses `task-server workspace-git` with that binding for bootstrap and recovery.
The export worker uses the same binding for push with a Contents write
token. The remote URL and configuration contain public repository identity.
The token is confined to the Git process and expires on GitHub.

Result-ref GC uses the individual project's repository registration. The
result handoff's repository ID and GitHub URL must match that registration.
The adopted App installation must cover the project repository with Contents
write. Ref, retention and review eligibility checks still apply. Refusals
stay retryable in the GC ledger and audit. If a push fails after a prior
attempt may have deleted the ref, GC uses a scoped read to confirm absence
before marking the cleanup complete.

For a cutover canary, retain the previous release, settings, keys and grants
through the rollback window. Rehearse on an isolated checkout with the old
SSH key and the host Git credential store outside its authorization path.

1. Clone and fetch with the documented commands. Compare the configured
   branch, history and fetched SHA with the workspace repository.
2. Run an export with changed content. Compare the commit and remote branch
   SHA and keep the export status and workspace write receipt.
3. Sweep an eligible, superseded canary result ref on a registered project.
   Verify the exact remote ref disappeared and the current ref survived.
   Keep the deletion audit and write receipt. Verify an unauthorized
   target is refused and its ref survives.
4. Interrupt a canary export or sweep, then retry. Check the backlog or GC
   ledger and audit. Compare the final ref with the expected commit or
   confirmed absence.

If rollback is required, stop the new writer before restoring the previous
release and settings. Keep the existing checkout and Task Server store,
including pending workspace observations and the GC ledger. At the end of
the rollback window, the GitHub owner revokes the old workspace deploy-key
registration and any superseded grant whose inventory shows no remaining
consumers.
