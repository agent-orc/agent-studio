# Runbook: renew provider authentication on an execution host

Use this runbook when a credential is confirmed missing, expired, or signed out.
A lone `ProviderUnauthorized` run is a diagnosis signal. Check the effective
source, a bounded real request, provider network and quota evidence, and a fresh
applicable official incident before starting renewal.

The authoritative store for environment-backed provider credentials is
`/etc/agent-runner/provider-auth.env`, owned by `root:agent` with mode `640`.
Codex browser authentication is stored separately in the runner user's native
Codex credential store. Both are host-owned. A provider probe uses the daemon
process environment and CLI status as authentication authority. It may also
read expiry and modification timestamps from native Claude and Codex credential
files, but never returns or logs token values. The runner now records a real
request outcome as `healthy`, `indeterminate`, `credential_invalid`,
`provider_incident`, `quota_exhausted`, or `network_failure`. An ambiguous 401
stays indeterminate unless an applicable official incident or a comparable
request on an independently known-good host corroborates a provider incident.
The comparison host uses its own credential; no credential is transferred.
For this path, each host must have an active credential identity and generation
in the Task Server metadata registry, and the identities must differ. The
runner reads only a bounded comparison projection from
`GET /api/v1/runners/{runnerId}/provider-comparison` through its own runner
identity. Registry sources must match both hosts' observed effective sources.
The other host must have a fresh capability advertisement that records a
matching normalized real request failure and a successful real request within
the preceding ten minutes.
Missing registry identity or stale comparison evidence leaves the 401
indeterminate. A 401 from the local status command still triggers the isolated
real request when the effective credential source is usable.
Repeated real-request 401s against the same generation also remain
indeterminate. An available official feed with no matching incident does not
prove the credential was refreshed. This probe slice has no trusted refresh
receipt; a missing effective source or issuer-confirmed nonrefreshable expiry
can still establish `credential_invalid` from local evidence.
The official feed is cached per provider and inaccessible, stale, or unrelated
status data remains unknown.

The real check uses the configured CLI selection and the CAR execution route,
read-only, in an isolated probe context and an empty scratch repository. It
has one 30-second deadline that spans the real request, the official
incident lookup and the independent-host comparison wait; evidence the
deadline cuts off remains unknown. When the deadline expires, the probe CLI
is stopped; the host-local probe lock is released as soon as it exits, and a
second probe never runs in the same clean context while it is still running.
It allows one in-flight check per provider, a daily
48-request ceiling, and a 30-minute maximum interval after a successful real
check. When that ceiling passes and the request budget is exhausted, the
outcome becomes `indeterminate`; the original real-success time is retained.
Any outcome other than a proven success gets a recovery request of its own,
also while the status command is degraded (AGT-3948). After a request that did
not prove access the next one waits 5, 10, 20, then at most 30 minutes; a
reported reset within that ceiling schedules it at the reset. Provider limit
answers are refunded to the budget, and a spent budget still allows one
recovery request per 30 minutes, so a limit window cannot leave the binding
without the request that proves the reset. The Task Server extends the
owner's canary window when the runner reserves it again right before the real
request. A binding that stays indeterminate behind an active status-command
session for 30 minutes is named `provider-auth-latched` by the auto-review
queue and queue-starvation watchdogs, with "restart the runner daemon on host
X" as the operator action; see
[the common problem](../common-problems/provider-auth-indeterminate-latch-after-limit/).
Successful work counts only for the same credential generation and ends any
pending run of explicit logout answers. Evidence a completed run records while
a probe is in flight, whether success or failure, is newer than the probe:
neither the pending status answer nor the pending real request replaces that
outcome, its degraded flag, or its success time for the same source and
generation. A status answer for a changed source or generation is still
published, while an in-flight real request for a replaced binding cannot
replace the current observation. An unreachable or failing official status
feed counts as missing evidence and never discards the real request result;
one cancelled caller does not cancel the shared cached retrieval. A degraded local status probe keeps the
original last-good timestamp and marks the evidence indeterminate after ten
minutes. Binary presence alone is
unverified. Legacy claim admission is unchanged in this slice; fleet reactions
and operator items remain owned by the later admission slice.

Claude now has the same host-owned sign-in as Codex (AGT-2759): **Sign in
Claude** starts `claude setup-token` as the runner user over SSH, streams back
only the browser verification URL, and writes the resulting token straight
into the shared EnvironmentFile on the host. The manual paste-token flow in
section 3 remains a fallback for hosts without a usable SSH target.

## 1. Confirm the affected provider and host

Check the provider's status page before repairing or renewing a previously
working login that starts returning HTTP 401. A provider incident can
produce the same symptom. For push or salvage errors, check
[GitHub Status](https://www.githubstatus.com/) first and follow the
[salvage recovery guidance](troubleshooting.md#slow-board-wiki-or-git-operations)
after service recovers.

Open **Workspace Settings > Execution Hosts** and inspect **Provider
authentication** on the affected host. The badge exposes these states:

- **OK**: a fresh capability snapshot reports usable provider authentication.
- **Retrying**: a timeout, network error, or token-refresh race occurred. The
  last-good capability remains usable while the probe retries.
- **Limited**: the provider rejected work at an account limit. Matching claims
  wait until the displayed reset time and resume after recovery is confirmed.
- **Expiring**: the CLI still confirms an active session, but credential
  metadata is inside the 14-day warning window.
- **Unavailable**: repeated explicit provider-login output confirmed that the
  account is genuinely signed out. Hover for detail such as `Not logged in`.
- **Unknown**: no current provider-auth advertisement exists, the advertisement
  is stale, or the runner is unreachable.

On older capability paths, provider transitions are retained in the capability recovery history. An
`OK -> Unavailable` transition creates an operator notification only after two
consecutive explicit login failures. Tool errors, generic exit 1 output,
timeouts, and rate limits never create a sign-in notification. A later positive
probe clears the matching provider-auth circuit and re-advertises recovery
without a runner restart. Ready cards show sign-in blocking only for the
confirmed unavailable state.

For a runner that negotiates `credential-health-v2` with the standalone Task
Server, use the typed `credentialHealth`, `serviceAvailability` and
`healthOutcome` fields before giving sign-in advice. A confirmed provider
incident pauses the matching service cohort and produces no renewal item.
An indeterminate 401 holds matching new claims while diagnosis runs; one
diagnosis item appears only after 15 minutes. A missing or confirmed invalid
effective credential produces one renewal item for its generation and exact
registry runbook. Quota and network outcomes retain their separate recovery
policies. The Task Server issues one bounded real-canary permit per held cohort,
and only a newer success for that permit's effective source and known credential
generation releases the hold. A status command, old last-good result or successful unrelated provider
cannot clear it. Active attempts continue to their ordinary fenced settlement.

If the runner advertises a credential expiry, Studio warns once when it enters
the final 14 days. An absent expiry is reported as unknown and is never guessed
from the secret.

When the standalone Task Server has registry records for the host, the host's
**Credentials** section lists each credential. A row shows its kind, effective
source, the Coding and Review services it serves, owner, last verification and
expiry or rotation date. Login status and service availability are shown
separately: **Provider incident · retry scheduled**, **Quota exhausted**,
**Network failure** and **Diagnosis pending** never offer sign-in. Only **Login
invalid · renewal needed** offers the primary renewal action, and that action
opens the matching flow for the host: section 3 for a Claude setup token or a
native Claude login, section 2 for Codex.

One reminder per credential generation appears at 14, 7 and 1 days before an
issuer or operator expiry or a rotation due date. It is shared by Coding and
Review, and it clears once the renewal produces a new generation. Viewers see
status only. Operators may renew provider logins. Repository, principal, peer
and administration credentials need the installation owner.

## 2. Renew Codex through Studio

**Precondition.** The ChatGPT account must allow device-code sign-in for
Codex: in ChatGPT open **Settings > Security** and enable the device-code
sign-in option for Codex (German UI: "Anmeldung per Gerätecode für Codex").
While it is off, the verification page shows a red notice and rejects the
code; enable it and choose **Try again**.

**First login or renewal.** A first login is a host where
`~/.codex/auth.json` does not exist yet for the runner user
(`test -e ~/.codex/auth.json || echo first-login`) and the badge says
`Not logged in`. A renewal replaces an existing file; the badge was
**Expiring** or **Unavailable** after earlier OK probes, and the credential
generation in the host's **Credentials** section changes once it completes.
Both paths use the same flow below.

1. On an **Unavailable** or **Expiring** Codex badge, choose **Sign in Codex**.
   The same action is available on a Codex Ready-card wait chip.
2. Have the Owner open the displayed verification link and enter the large
   one-time code because this grants account access to the host.
3. Leave the dialog open while it polls the session handle. Codex stores the
   resulting credential on the execution host, not in Studio.
4. Wait for the dialog to close after a fresh `provider-auth:codex` probe reports
   **OK**. Studio best-effort restarts installed runner units after
   `codex login status` succeeds so that probe is published promptly.

The remote login process is killed after 15 minutes. Studio keeps no token or
auth file and discards the displayed URL and code at terminal completion. One
`provider_sign_in` operator-feed event records only host, provider, actor, and
outcome. If the browser flow fails, choose **Try again**; do not fall back to
copying `~/.codex/auth.json` from another machine.
If unit restart is unavailable, the ordinary provider-probe cadence remains the
fallback.

No restart is required for the probe to see the new login. The auth probe
runs in its own clean-context home and re-acquires it when the native
credential generation changes; acquiring links a shared credential file that
is missing or a dangling link (AGT-3216). Review containers without systemd have no runner units: once `codex login status` succeeds,
the next probe, normally within five minutes, reports **OK** without a
container restart. Before AGT-3216 a probe home created while no
`auth.json` existed stayed unlinked until the home was renamed and the
container restarted; that workaround is no longer needed.

- Check the installed Codex CLI version first when a new model returns 400
  with “not supported when using Codex with a ChatGPT account.” Retry with
  a newer supported CLI. If the error persists, inspect only the local ID
  token's `chatgpt_plan_type` claim, without copying or printing the token.
  A downgraded plan must be resolved on the account.

## 3. Renew Claude through Studio

**Host-owned sign-in (preferred).**

1. On an **Unavailable** or **Expiring** Claude badge, choose **Sign in
   Claude**. The same action is available on a Claude Ready-card wait chip.
2. Open the displayed verification link in a browser and complete the sign-in
   flow.
3. Leave the dialog open while it polls the session handle. The resulting
   long-lived token never leaves the execution host: the remote script writes
   it directly into `/etc/agent-runner/provider-auth.env` and restarts the
   installed units.
4. Wait for the dialog to close after a fresh `provider-auth:claude` probe
   reports **OK**.

The remote process is killed after 15 minutes. Studio keeps no token and
discards the displayed URL at terminal completion. One `provider_sign_in`
operator-feed event records only host, provider, actor, and outcome. If the
browser flow fails, choose **Try again**; do not fall back to copying
`~/.claude/.credentials.json` from another machine.

**Manual paste-token fallback**, for a host without a usable SSH target:

1. Open the affected host in **Execution Hosts** and choose **Set up agent
   host**.
2. In **Provider authentication**, select `CLAUDE_CODE_OAUTH_TOKEN` or
   `ANTHROPIC_API_KEY` and paste the replacement value.
3. Choose **Provision and verify**.
4. Wait for **Latest runner probe: OK**. The dialog clears the input after both
   successful and failed requests.

Studio sends the value to the selected host through SSH stdin. It never places
the value on the SSH command line, in shell history, in the setup task, in the
Studio database, in logs, in the repository, or in `results/`. The host
atomically updates the shared file, restarts the installed Coding and Review
units, verifies only the variable name in `/proc/<MainPID>/environ`, and waits
for a newer runner probe.

Provisioning one Claude credential replaces the other Claude variable while
preserving entries for future providers in the shared file.

## 4. Verify recovery

The next provider probe normally arrives within 60 seconds. Recovery is
complete when all of these statements are true:

1. The host badge is **OK** and its timestamp is fresh.
2. The newest recovery-history entry records `unavailable -> ready`.
3. Ready cards no longer show the provider sign-in wait reason.
4. A normal probe card can be claimed and completed on that host.

A card that already reached Human Review after an auth failure is not moved
automatically. Requeue it only after the host badge is **OK**.

If the EnvironmentFile installation succeeds but no new advertisement arrives,
inspect the Coding and Review unit state and the runner journal. Do not paste the
credential into a diagnostic command. The safe host-side checks are:

```bash
sudo stat -c '%U:%G %a %n' /etc/agent-runner/provider-auth.env
sudo systemctl is-active agent-host.service agent-runner-review.service
sudo journalctl -u agent-host.service -u agent-runner-review.service -n 100 --no-pager
```

## 5. Prohibited recovery paths

- Do not create a provider-specific `claude.env` file. There is exactly one
  provider EnvironmentFile.
- Sign in separately on each host. Copying workstation credentials such as
  `~/.claude/.credentials.json` or `~/.codex/auth.json` can invalidate both
  logins when the provider rotates the refresh token.
- Do not put a token on an SSH command line, in a task prompt, or in a card.
- Do not edit the Studio database or repository to distribute a credential.
- Do not treat a systemd restart alone as renewal. Recovery requires a fresh
  provider-auth probe.

## 6. Typed runbook operations

Task Server executes the three incident runbooks in
[`docs/credentials-and-logins/runbooks.json`](../../credentials-and-logins/runbooks.json)
as versioned data (AGT-2979). Each step is an allowlisted adapter opcode; the
catalogue cannot carry a command to run. The routes need the existing
`management` scope and are listed in the
[Task Server bus contract](../../task-server-bus/index.html#credential-runbook-contract).

| Observed facts | Runbook | Recovery policy |
|---|---|---|
| Claude credential confirmed `credential_invalid` and a refresh session shared across hosts | `RB-CLAUDE-ROTATION` | One renewal item; pause for browser consent; retire only after both units prove the new generation |
| Codex `unauthorized` with an official applicable incident or an independent known-good match | `RB-CODEX-INCIDENT` | Service-cohort hold, 60/120/300-second retries, recovery canary; no operator item and no rotation |
| Codex `unauthorized` without corroboration | none | Stays indeterminate; diagnosis item only after 15 minutes; no sign-in advice |
| Workspace repository credential whose required access is unverified | `RB-GITHUB-WORKSPACE` | Repository-scoped repair; administrator registers the public key explicitly |

Start with `intent: "diagnose"`. A null fact gives `diagnosis-only` and no
repair step runs. Repair needs a separate `repair` intent and the current
registry generation. For Claude, the operation reserves the existing sign-in
renewal under `{operationId}.login`; open the Claude sign-in with that key as
its idempotency key so browser consent attaches to the same receipt. The
sign-in must reach Task Server as the same actor that started the operation;
a different actor gets `renewal-idempotency-conflict` and no second login is issued. Deploy-key
steps are recorded by the host operator or the repository administrator
through the steps route; Task Server never contacts GitHub or the host.

A retry of the original diagnosis request keeps its operation after repair is
explicitly authorized through `/run`. The operation retains `initialIntent`
separately from its current `intent`. Receipt order follows that operation's
runbook and version. Journal updates compare a durable revision, so a stale
request receives `runbook-operation-conflict`; reload the operation before
retrying. Matching final step receipts remain idempotent.

`POST /api/v1/management/credential-runbook-operations/{operationId}/cancel`
cancels an operation before credential custody changes are dispatched. It is
idempotent and requires the same management scope. Once a host or provider
renewal has been authorized to issue, stage, install or retire credentials,
the route returns `runbook-recovery-required`. Finish or roll back through
the existing host/provider renewal flow and submit its proof before settling
the runbook. Cancellation never revokes credentials or clears a provider
incident hold. Completed operations retain their terminal outcome.

### Codex sign-in pool

On runner startup, the native Codex home is moved into entry 1 of the adjacent
`<CODEX_HOME>-sign-ins` directory. The old directory path links to entry 1 so
existing chat logins and native refreshes still work. Hosts without directory
link privileges retain the original home as entry 1. In Execution Hosts,
expand Credentials to see signed-in entries and their occupancy. The Owner can
choose Add Codex sign-in or Sign in again on an idle entry. Each action uses the
existing device flow on the selected runner, with `codexEntryId` in the device
login request (zero creates an entry, positive values renew an entry, omission
retains entry 1). The runner verifies the new login before reporting success.
Never copy `auth.json` from one sign-in entry or host to another.
