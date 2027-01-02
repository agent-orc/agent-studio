# Security overview

<!-- append-only:security-overview:start -->

> **Status note (2026-07-07).** ADR-0059 promotes **remote execution** (Linux
> runner hosts + a central task-server URL) from explicit non-goal to a major
> goal. The "local-only" situation below still describes the **current,
> deployed** state and stays accurate until the remote phases land — but the
> product-thesis framing is superseded, and this document must be rewritten
> with a real threat model (auth on the central URL, SSH-provisioned runner
> hosts, per-runner identities) **before** any port is exposed beyond SSH.
> Plan of record: [concepts/distributed-agent-studio-target-architecture.md](../../concepts/distributed-agent-studio-target-architecture.md)
> (the central-URL auth boundary and runner split gate the remote phases).
>
> **Target clarification (2026-07-13).** The required human login, Runner
> service identity, HTTPS boundary, audit, and management model is now defined
> in [Distributed Agent Studio target architecture](../../concepts/distributed-agent-studio-target-architecture.md#8-security-baseline-for-an-internet-reachable-server).
> The local-only text below is current-state documentation, not the networked
> target.

Agent Software Studio has two explicit security profiles. They solve different
problems and must not be confused. This page is the networked-threat-model
rewrite required by ADR-0059 before any port is exposed beyond SSH; the target
contract lives in
[Distributed Agent Studio target architecture](../../concepts/distributed-agent-studio-target-architecture.md#8-security-baseline-for-an-internet-reachable-server).

| Profile | Intended use | Network exposure | Authentication |
|---|---|---|---|
| `local` | One trusted operator on one machine | Loopback only | No network authentication; `X-Client-Id` is attribution only |
| `networked` | One small organization using a separately hosted Task Server | HTTPS through the reference reverse proxy | Human server sessions, scoped API tokens for tools, and distinct Runner service credentials |

`X-Client-Id` is attribution in both profiles. It is never proof of identity.
The networked middleware derives the authenticated principal from the secure
session cookie, API token, or Runner bearer credential and records any supplied
`X-Client-Id` separately.

The local management plane has one deliberate profile-specific trust rule:
requests to `/api/v1/management/*` are accepted without a human session only
when they arrive over loopback as the seeded `X-Client-Id: local-default`
operator. This preserves account-free single-seat operation without turning
`X-Client-Id` into a network credential. A Studio whose hosts reach it through
SSH tunnels should set an [operator port](../setup/github-app.md#keep-the-tunnels-out-of-the-operators-routes)
so those hosts cannot reach the routes that decide who may reach what. In the `networked` profile every
management request requires a human owner or operator session; anonymous
requests return `401` with the Studio login entry.

Local operations that start a process or change local state carry explicit effect
metadata even when exposed as GET. With `Security:OperatorListenerPort` set,
the CLI probe, model discovery, model recommendations, quota reads that can
refresh probes, and fixture scans require that listener. Foreign Origins are
refused even on the operator port or without a configured split. Cached quota
history remains a read on the ordinary listener.

Stable updates use `POST /api/devtools/update-stable` on the operator listener
with a registered `X-Client-Id`. The POST returns `202` with `operationId` and
`streamUrl`; an update already running returns `409`. The existing
`GET /api/devtools/update-stable/stream` only subscribes to the latest authorized
operation, or to that operation with `?operationId=<id>`. Without an operation
it returns `404`; it never starts a process. Read subscribers may use the
ordinary listener without a client identity. Both routes still require
`DevTools:UpdateStableEnabled=true`. Disconnecting a subscriber does not cancel
the updater. Only the latest operation is retained in memory, with up to 2,048
output events of at most 16,384 characters each; a backend restart clears it.
The current update console's GET subscribes only; callers starting an update
must migrate to the POST before opening the returned stream URL. These local
routes remain absent from networked hosts. Existing Owner and token floors
are unchanged.

In the networked profile, checkout sync and runner-host provider authentication
and sign-in are Owner-only. URL start rules run with a minimal child environment
that excludes the Studio API's credentials and service configuration. Host Git
processes disable repository hooks and fsmonitor and require explicit bare
repository access. The selected mitigation for repository scripts is the
Owner-only checkout sync gate; the Owner remains responsible for code promoted
into the developer checkout before starting a URL preview. Clearing the child
environment does not isolate a start rule: it still runs as the Studio API user
and can read absolute paths accessible to that account. Networked build-profile
validation is refused until a remote validation protocol is available; profile
edits and URL target changes require the Owner.
In the networked and public-demo profiles, host Claude one-shots use a
temporary empty working directory, disabled tools, and an empty strict MCP
configuration. The spawn boundary disables Claude attachments, and the shared
stdin boundary replaces every `@` in delivered prompt text so punctuation and
zero-width characters cannot introduce file mentions. Security file and wiki
companion writes refuse delivered links; security file and metadata routes
require the Owner in the networked profile. This
boundary protects against CLI file expansion; it does not isolate the CLI
process from host files accessible to the Studio API user. The trusted local
profile retains host build validation with its operator environment and gives
URL start rules the local environment. Its canonical Claude one-shot runner
keeps the requested working directory and tools.

**Accepted risk for single-team installs (2026-10-25), narrowed by SM-11.**
On a host still running agents with the process executor, a Developer-authored
card can read that host's provider credentials and other projects'
checkouts, so everyone allowed to submit coding work to it is one trust group.
SM-11 (see [Per-attempt containment](#per-attempt-containment-sm-11)) makes
the per-attempt work container the Linux default once a host's canary verdict
is go, removes the host service user from the container-runtime group, and
binds attempt tokens to one finished-or-live attempt. Until a host has a go
verdict, and for detached Claude and Codex coding and review sessions until
provider attempt tokens exist, the accepted risk still holds for that host. Do
not admit a second team to a host before `agent-host work-container check`
reports `contained-default` for its roles and the containment probe passes.

## Networked threat model

The central URL contains task prompts, code and review evidence, CLI output,
project configuration, live events, and controls that start agents. Assume the
internet is hostile, credentials can be phished, browsers can be induced to
send cross-site requests, and a Runner host may need to be removed quickly.

The profile protects against anonymous reads and writes, password database
disclosure, session theft through JavaScript, browser CSRF, credential replay
after revoke or expiry, over-scoped Runner credentials, anonymous SignalR
reconnects, accidental cleartext exposure, and secrets appearing in shipped
Runner logs. It does not claim to protect a project from an authorized agent
that is already allowed to edit that project's checkout.

## Identity and authorization

- The first successful HTTPS bootstrap creates the sole initial owner and then
  closes permanently.
- Human passwords are stored as versioned salted PBKDF2-SHA512 hashes with
  600,000 iterations. Login failures are limited per client (10 failures,
  then a 15-minute lockout) and per username across clients (20 failures per
  15 minutes, then a short per-client delay). Full tracking tables keep their
  active budgets and fall back to fixed-size overflow counters. The settings
  are under `Security:LoginThrottle`; the
  [Studio website guide](../setup/studio-website.md#login-protection-behind-cloudflare)
  describes them. Password resets create a temporary password, revoke existing
  sessions, and force a change at the next login.
- Human sessions use a random opaque token stored only as a SHA-256 hash on the
  server. The cookie is `Secure`, `HttpOnly`, `SameSite=Strict`, host-only, and
  has an 8-hour idle limit and a 7-day absolute limit by default. The cookie's
  maximum age is the absolute limit; the server enforces idle expiry on every
  request. The readable CSRF cookie has the same maximum age, so a browser
  restart preserves both proofs until the session expires. Browser mutations
  require the matching CSRF header. Because SameSite does not separate sibling
  hosts of one site, every unsafe request that carries a session cookie, and
  every sign-in, bootstrap, or invitation acceptance, must also carry a matching `Origin` or
  `Sec-Fetch-Site: same-origin`. Event streams (`/hubs/*` and every WebSocket
  upgrade) that carry a session cookie are checked on every method: a present
  `Origin` must match, a present `Sec-Fetch-Site` must be `same-origin`, and
  `Origin: null` is refused. Requests without either header from non-browser
  clients stay allowed. The networked profile accepts only the `__Host-`
  session cookie and sends it with `Secure`, `Path=/`, and no `Domain` attribute.
  Studio exposes an explicit sign-out action; a logout or API 401 tears
  down browser polling and SignalR before returning to the login gate.
  Bootstrap, invitation acceptance, and login record the resolved client address
  and a bounded browser device label on every new session.
- Browser storage never holds a password, a session cookie, or a CSRF value.
  The phone view keeps a copy of what the person last saw in IndexedDB
  (`atp.studio.mobile.copy`): the open questions, the document list, the Now
  page, the team of the chosen workspace, the numbers of the projects, the
  titles of the goals of opened projects, the last ten opened documents, and
  answers that were not sent. It exists so the phone app opens at once and can
  be read without a connection.
  The copy belongs to one person:
  - It carries the person's ID, the last access status, and a SHA-256 digest of
    the CSRF cookie, which recognizes the session without storing its proof.
    The app opens the copy before the server answers only if the browser still
    holds the same session and the server confirmed the person in the last seven
    days, the default absolute session limit. The standalone Task Server's CSRF
    cookie ends with the browser, so there a missing cookie is accepted.
  - Signing out, a refused or expired session, and another person's sign-in
    delete the whole copy. The reason: a phone is shared, lost, or signed out
    from the desktop, and the next person must not read the first person's
    questions and documents. Every read and write checks the owner in the same
    transaction, so an answer that arrives after the sign-out is not stored.
  - A device without a connection cannot learn that its session was revoked. It
    shows the copy until it reaches the server or the seven days are over. The
    copy is not encrypted beyond what the device does, so use a screen lock.
  - The service worker stores only the program files. It must not cache `/api`
    answers: its cache is keyed by address, not by person, and a sign-out
    does not empty it.
  - In local storage, `atp.studio.person` names the owner of the reading marks
    (`atp.studio.mobile.reading.v1`) and of unsent Dossier answers
    (`atp.workbench-decision-drafts.v1`), and `atp.studio.mobile.messages` holds
    the person, endpoint, mode and quiet time of this browser's push
    registration, without its keys. Signing out and another person's sign-in
    delete all four; an expired session keeps them for the same person.
    Theme, view choice, and visit count describe the device and stay.
- Owner, Admin, Developer, Approver, and Viewer must enroll an authenticator or a
  WebAuthn passkey. Their permissions include run operation, deployment or
  approval, secrets, or access; Viewer holds `secrets.read` for metadata. An
  account without a factor receives a limited session for factor setup. Once
  any user registers a factor, every password sign-in requires its
  authenticator code, a one-use recovery code, or a WebAuthn passkey assertion,
  including Product sign-ins. Every step-up requires a registered second
  factor. TOTP setup presents the secret, a locally generated QR code, and an
  `otpauth://` link. Enrollment returns recovery codes once; store them away from
  the browser. Passkey ceremonies require user verification and bind the
  challenge to the current origin and relying party. Each user can list active
  sessions with device, address, creation, and last-use times, revoke one, or
  revoke all other sessions. A signed-in browser shows a notice when it sees a
  newer session. The Owner can do this for any user. Live hub
  connections recheck their session every 15 seconds so revocation closes them.
  Revoking sessions from a user's Access row requires a fresh
  authenticator code, recovery code, or passkey assertion for exactly that
  revocation. Sign-in itself does not grant step-up authority.
  Disabling a person asks for confirmation and revokes open sessions immediately.
  If the browser session ends while Studio verifies the current password,
  `POST /api/auth/change-password` returns 401 `authentication-required`.
  The password and other sessions stay as they were.
  A correct-password sign-in to a disabled account explains its state. A signed-in
  person with no project access sees a single instruction to ask the owner.
- **A step-up confirms one named action (AGT-5464).** On the networked monolith
  a confirmation names a catalogued action (`StepUpActions`) and the exact
  request it is for: method, path, query, and body. Studio computes the
  parameter digest of that request with the function that also binds operator
  approvals, and stores the action and the digest with the confirmation. The
  confirmation admits that request once within five minutes. Another action,
  or the same route with other content, answers 403 `step-up-other-action` and
  leaves the confirmation in place, so the confirmed action still works. No
  confirmation, a used one, or an expired one answers 403 `step-up-required`.
  A session holds one confirmation at a time; a new one replaces it. A
  confirmation from before this rule has no action and counts as none.

  | Method and route | Body and answer |
  |---|---|
  | `POST /api/auth/step-up` | With an authenticator or recovery code: `code` and `purpose`. With a passkey: `passkey`, the assertion for the last options; its purpose came with them. Answers 204. |
  | `POST /api/auth/passkeys/step-up-options` | `purpose`. Answers the passkey options and keeps the purpose with the pending challenge. |

  `purpose` carries `action`, `method`, `path` (escaped, without the query),
  `query` (as sent, empty for none), and `body` (the exact body text, empty
  for none). A purpose Studio cannot use answers 400 before the factor is
  checked, so a code is not spent: `step-up-purpose-required`,
  `step-up-action-unknown`, `step-up-purpose-invalid`, or
  `step-up-content-too-large` (a body above 16 MiB).

  The Studio dialog states the action in one sentence above the code field and
  the passkey button, and asks again when the content changes. A bulk decision
  of approvals is one request, so one confirmation covers exactly the shown
  list. `StepUpPurposeGuardTests` lists every caller that spends a
  confirmation and fails for one without a catalogued action. The standalone
  Task Server keeps its own step-up, which is not bound to an action.
- **Confirming devices for the Owner (AGT-5470, Owner decision 27 December 2026).**
  In the networked Studio, open **Access > Sessions** on a browser you control.
  Select **Mark this browser** and verify a second factor. A browser keeps its
  authority across sign-ins for that Owner until removal or cookie loss. Studio
  issues an opaque random value in the host-only `__Host-agentstudio-confirming`
  cookie with Secure, HttpOnly, SameSite=Strict and Path=/ over HTTPS. Only its
  hash enters the identity store. Removing the device invalidates the hash
  immediately, including for a verification already given. Use the date and
  current-browser label under Sessions to identify a browser. Keep recovery codes
  offline. Marking a further browser requires confirmation by a marked browser,
  a security key, or a one-use recovery code. A browser waiting to be marked
  holds a candidate cookie that gains authority only on confirmation.

  With neither a confirming device nor a known security key, existing second-factor
  rules apply. Access reports this state. Once either exists, the Owner verifies
  protected changes on a marked browser or with a security key in any session.
  A security key is a WebAuthn credential with backup eligibility and backup state
  clear at both registration and signed assertion. A synchronized passkey or an
  older registration without that information qualifies as an ordinary factor.
  A code given on a different browser cannot spend a marked browser's step-up.

  The server list is `ConfirmingDevicePolicy`. It covers API and service account
  token issuance, role bindings and role-bearing memberships, people and accounts
  created with access, widening or restoring user access, password resets,
  authenticator and passkey registration, replacement and removal, and confirming
  device changes. It also covers approving any of the following operator operations,
  including in a bulk approval, and changing their confirmation levels.
  `access.change`, `grant.change`, `catalogue.change`, `secrets.change`,
  `keys.rotate`, `host.enrollment`, `data.delete`. Other approvals keep their
  usual level. Revoking tokens or ending sessions, pausing work and operating the
  kill switch never need a confirming device.

  **Requests from another browser.** After a valid ordinary step-up, the
  attempted change returns 409 `confirming-device-required` with “Confirm this
  on your confirming device.” It spends the verification and records the exact
  action for 15 minutes. Open **Access > Waiting requests** and reload on the
  confirming device. In an unmarked browser, select **View requests with a security key**
  and use the registered key to read requests from other sessions. Check the
  target, parameters and deadline, select **Confirm request**, then verify a
  fresh factor on a marked browser or use the security key again. The confirming browser sends
  the original request. One-time credentials and factor setup appear there.
  Studio binds the request to the same user, action and digest, checks the
  current authority and spends the request under the identity-store lock. An
  expired, used or untrusted decision returns 409 `confirmation-ended`.
  The queue lives in process memory, so a restart or an ended initiating session
  cancels the request. Start again if needed. No pending body enters the audit
  log or the access-state file. With 128 queued requests or a body over 65,536
  characters, Studio returns 429 `confirmation-limit`. Confirm directly on a
  confirming device in that case.

  **API for Sessions and Waiting requests.** All routes require the active
  Owner's session. Mutations use the usual CSRF proof and a fresh step-up for
  the exact request. Existing clients omit the optional `purpose.confirmationId`
  on `POST /api/auth/step-up` or `POST /api/auth/passkeys/step-up-options`.
  An invalid id format returns 400 `confirmation-id-invalid` before verification.
  To confirm a waiting action, set it to the waiting row's 32-digit hexadecimal `id`, use that
  row's `action`, `method`, `path`, `query` and exact `body` in the purpose, then
  repeat the original HTTP request with the same content. Confirmation admits
  one execution through the original handler. The result uses its usual format.

  | Method and route | Details |
  |---|---|
  | `GET /api/auth/confirming-devices` | Returns `devices` (id, markedAt, current), `hasSecurityKey`, `factors` (id, name, securityKey) and `requests` (id, action, method, path, query, body, operation, expiresAt). A marked browser sees the Owner's queue. Other browsers see requests of their own session. |
  | `POST /api/auth/confirming-devices/requests` | Send `{}` with a fresh `device.requests` passkey step-up. A registered security key returns the same overview with the Owner's full queue once. Missing or malformed JSON and unexpected fields return 400 before the proof is spent. An ordinary factor returns 403 `security-key-required`. Reading leaves the browser unmarked. Confirming still needs a fresh proof for the selected request. |
  | `POST /api/auth/confirming-devices` | Send `{}` with `device.mark`. The first browser may use a second factor alone. A later remote confirmation activates the initiating browser's candidate hash. Success returns 204. |
  | `DELETE /api/auth/confirming-devices/{id}` | Use a device id from the overview with `device.remove`. Returns 204 or 404 for an unknown or removed id. |
  | `DELETE /api/auth/factors/{id}` | Use a factor id from the overview with `factor.remove`. Returns 204, 404 for an unknown factor or 409 `last-factor` if no other registered factor would remain. |
  | `DELETE /api/auth/iam/bindings/{id}` | Once protection is enabled the Owner confirms `role-binding.remove`. Removing a role through user or group updates uses the matching user or group step-up action. |

- **Creating or widening access needs a fresh second factor (AGT-5465).** The
  store method that saves the change spends the step-up, after it has checked
  the request, so a refused request creates nothing and an invalid one costs no
  confirmation. Without a step-up the answer is 403 `step-up-required`, with one
  for another request 403 `step-up-other-action`. Emergency stops and revocations stay available. The confirming-device
  rule above also covers removing role bindings for a protected Owner.

  | Change | Route | Step-up action |
  |---|---|---|
  | API token | `POST /api/auth/api-tokens` | `api-token.create` |
  | Service account with a role | `POST /api/auth/iam/service-accounts` | `service-account.create` |
  | Service account token | `POST /api/auth/iam/service-accounts/{id}/tokens` | `service-account.token.create` |
  | Role binding | `POST /api/auth/iam/bindings` | `role-binding.add` |
  | New members of a group that carries a role | `PUT /api/auth/iam/groups/{id}` | `group.members.add` |
  | Operator agent with a role | `POST /api/auth/iam/operator-agents` | `operator-agent.create` |
  | Operator agent session, and its renewal | `POST /api/auth/iam/operator-agents/{id}/sessions`, `POST .../sessions/{sessionId}/renew` | `operator-session.start`, `operator-session.renew` |
  | New user, invitation | `POST /api/auth/users`, `POST /api/auth/invitations` | `user.create`, `user.invite` |
  | More access for a user, or enabling one | `PUT /api/auth/users/{id}` | `user.access.widen` |
  | Password reset by the Owner | `POST /api/auth/users/{id}/reset-password` | `user.password.reset` |
  | Runner enrollment code | `POST /api/auth/runner-enrollments`, management command `runner-enrollment-create` | `runner-enrollment.create` |
  | New runner credential | `POST /api/auth/runners/{id}/credentials`, management command `runner-credential-rotate` | `runner.credential.issue` |
  | More projects for a runner | `PUT /api/auth/runners/{id}/projects` | `runner.projects.add` |
  | Automatic credential renewal turned on | `PUT /api/auth/runners/{id}/renewal` | `runner.renewal.enable` |
  | None: revoking a token, session, credential, code or standing grant; removing a binding or member without device protection, removing a group, agent or account; disabling a user; less access or fewer projects; renewal off; the kill switch | the matching `DELETE`, `PUT`, `revoke` and `end-all` routes | |

  Ending the sessions of another user keeps the `session.revoke` step-up of the
  person's row; in an emergency, disabling that user ends them without one. The
  first Owner of a new installation is created without a step-up, because no
  factor exists yet. In Settings > Access and Settings > Task Server the
  dialog opens over the form; closing it changes nothing and keeps every entry.
  A script confirms with `POST /api/auth/step-up` first, for exactly the body
  it sends next; `deploy/networked/rehearse-runbooks.sh rotate` shows it.
  `AccessRouteStepUpGuardTests` holds the inventory of all access routes and
  fails for a new route without a mark.
- The project setting **Release finished cards after a green deploy**
  (`PUT /api/projects/{projectName}/green-deploy-release`, AGT-5469) replaces a
  person's release decision, so only an active Owner's Studio session changes
  it, and every change in either direction consumes one fresh step-up with the
  action `project.green-deploy-release.set` for the exact setting request. A
  project maintainer, an operator agent and every API token are refused with
  403 `owner-required` or a permission error; an Owner without a step-up gets
  403 `step-up-required`, and one with a step-up for another request or value
  403 `step-up-other-action`. The control-plane audit records each change under
  the same name. The
  [task contract](../../system/domains/tasks.md#release-after-a-green-deploy-agt-5469)
  shows the `purpose` to send and describes what the setting releases.
- The project setting **Read the morning round aloud** (AGT-5606) sends the
  texts of the morning round to Google, which may use them in the free tier. It
  is off by default, and only the Owner changes it, signed in as a person. With
  the setting off, a round sends nothing. The key is sent in a header and
  appears in no answer, log or file outside the secret store. The
  [speech contract](../../system/contracts/filesystem.md#speech-agt-5606)
  lists the routes.
- The project setting **Daily update to listen to** (AGT-5594) sends the script
  of the daily update to Google, which may use it in the free tier. It is off by
  default, and only the Owner changes it, signed in as a person. One project of
  the update that is switched off stops the sound of the whole update. A person
  gets an episode only with the right to read every project in it. The
  [daily update contract](../../system/contracts/filesystem.md#daily-update-agt-5594)
  lists the routes.
- On the networked monolith, `GET /api/auth/status` returns the signed-in
  user's factor capabilities in `user.hasFactor` and `user.hasPasskey`.
  Both are booleans. An enrolled authenticator or at least one registered
  passkey sets `hasFactor` to true. Studio offers **Use passkey** only when
  `hasPasskey` is true. If `POST /api/auth/step-up` receives an authenticator
  code from an already accepted time step within the matching window, it
  returns HTTP 401 with `error` set to `totp-already-used`. Retry with the
  next authenticator code or an unused recovery code.
- Adding or replacing an authenticator or passkey on an account with an existing
  factor requires a fresh, session-bound step-up for that setup. It admits the
  start of the setup and its completion. A recovery-code sign-in grants
  one factor enrollment within five minutes when device protection is off.
  With protection enabled, use a recovery code to mark a replacement browser
  first. Studio displays the number of remaining codes. Factor binding, replacement, recovery-code use, and recovery
  code regeneration are recorded in the IAM audit with actor, session, and time.
  The Owner sees factor presence and last change for each user in Access, along
  with the factor activity history.
- The standalone Task Server Studio session uses the same 10-failure client
  lockout, 20-failure username budget, 15-minute window, 8-hour idle expiry,
  and 7-day absolute expiry as the networked monolith defaults.
- Runner chat status uses the `projectName` query as its project address;
  integration lease status uses the project in its path. Runner chat usage,
  queue-health collections and recommendations require a workspace binding. Status, the orchestrator feed and token aggregates retain
  their existing handler filtering for project-scoped readers. New runner
  literal routes default to workspace scope.
  Legacy integration lease acquire, heartbeat and release require
  `runner.lease`, the enrolled Runner ID in the request, and a Runner binding
  covering the requested project. The existing branch, lease ID and fencing
  token checks still decide which lease may be renewed or released.
- Viewer sessions, service accounts and API tokens may call the read-only
  POST helpers `execution-readiness-probe`, `deployment/compile`,
  `token-pricing/calculate` and `token-pricing/what-if` with the declared read
  permission and appropriate project or workspace scope. Browser sessions
  still require a valid CSRF token and trusted origin for these helpers.
  Declaring a read permission on another POST does not admit Viewer mutations.
  A viewer may also send `POST /api/journal/visit`, which stores only when that
  person last opened the [journal](../journal.md).
  Existing acceptance-readiness admission, Owner requirements and API token
  mutation floors remain unchanged.
- Roles are intentionally small: owner manages identities and all projects,
  operator reads and mutates allowed projects, contributor (shown as Product)
  reads assigned projects, creates wishes and cards, edits Backlog and Ready
  cards, uses project and card chat, comments on previews, and accepts a
  Human Review delivery; reviewer reads assigned projects and decides
  Human Review cards (accept, or send back with a note) and nothing else;
  viewer is read-only. A contributor cannot access
  credentials, hosts, settings, quotas, merges, promotions, or raw logs.
  Product cards carry no run controls: project defaults choose the CLI, model,
  and mode, and the card records the signed-in user as creator. Signed-in viewers
  receive only user IDs and display names for card attribution. Product
  sessions read only screenshot, HTML, and Markdown result files and never run
  conversations, session events, or agent work detail. The shell lists a
  Product session's workspaces, projects, and watch paths through the same
  binding-filtered collections, without host checkout paths. The per-route task
  contract is in
  [Product session task access](../../system/domains/tasks.md#product-session-task-access-agt-3182).
  Production approval is a separate grant that an owner gives for one assigned
  project. Operator, contributor, and viewer are scoped roles. Their project membership list
  restricts project routes; an empty list grants no project, and only the
  explicit `*` entry grants every project in this single organization. The
  route or addressed task decides the project; a `?project=` query value may
  only narrow that decision and never replaces it. Workspace task lists,
  Runner status and feed data, registry data, and global search results are
  filtered to the same allowed-project set. Body-addressed task-set mutations
  (reorder, batch-move) carry their targets in the request body, so their
  handlers enforce membership on every affected task; a single-task route whose
  project cannot be resolved is denied rather than allowed, so an unresolved
  project never becomes an authorization bypass. SignalR connections and
  subscriptions honour the forced password change and join only the groups
  of allowed projects.
  Preview comments are appended to the card timeline through
  `POST /api/tasks/{jobId}/preview-comments`, with the authenticated user as
  actor and the preview ID as the reference.
- A mapped route can declare a minimum role (`StudioRoleRequirement`), which
  the networked profile enforces for sessions and API tokens. Every local
  first-run route (`/api/first-run/...`: Git setup and repository probe, read
  and write) is mapped only in the local profile and requires the owner,
  matching the Task Server runner Git setup routes; others get
  `403 owner-required`. A networked checklist uses the Task Server plane. When
  the monolith has no Task Server connection, the checklist reports that the
  plane is unavailable. `AccessSecurityRouteInventory` lists the owner-only
  route families, and its test fails for any mapped route there without the
  declaration. The local loopback profile is unchanged.
- In the networked profile, creating, updating, removing, or reordering a
  repository-identifying project URL requires the owner, including candidates
  that are not currently selected. The project, actor, selected URL before and
  after, candidate lists before and after, and timestamp are written with the
  project mutation in `<TaskRepository>/.metadata/projects.json`.
- In the networked profile, only the owner can create or change project URL
  start rules, start a saved rule, or run a temporary rule through the URL test
  endpoint. Rule changes are audited with before and after digests in the same
  project registry write. Repository checkout and root path changes also require
  the owner. Login health fails when a resolved visitor address is an internal
  peer, indicating a broken trusted proxy chain.
- In the networked profile, the readiness and diagnostic checks never request
  a loopback or link-local project URL (`localhost`, `127.0.0.0/8`, `::1`,
  `0.0.0.0`, `169.254.0.0/16`, `fe80::/10`), typically one carried over from a
  laptop setup. The URL reports `local-only` and the UI shows `local only`
  instead of offline. A process Studio itself runs for the URL on the server is
  still checked. `ProjectUrlProbePolicy.Decide` owns this rule. The host also
  skips CLI model discovery and answers from the registry catalogue
  (`networked-registry`).
- Owners mint short-lived one-time Runner enrollment codes. Enrollment reveals
  one service credential once. The server stores only credential hashes.
  Credentials carry explicit scopes, an expiry (30 days by default, see
  [Runner credential binding](#runner-credential-binding-sm-9)), last-use
  time, and independent revocation. Rotation creates an overlapping credential
  so the old one can remain valid until the new daemon is proven.
- Settings > Access lets the owner invite, update, reset, or disable users;
  manage role bindings, groups, and service accounts; create and revoke named
  API tokens; create, list, and revoke runner enrollment codes; and revoke
  enrolled runners. API tokens use the operator or viewer role and an
  explicit project list (`*` grants all projects). An operator token binds the
  narrow `operator-agent` role (OP-1, below); Settings > Access shows that role
  name on the token. Without `expiresAt` a token expires after 30 days; the
  maximum stays 365 days. The creation response shows
  the secret once; subsequent lists expose metadata only: creator, expiry,
  last use, and revocation. The existing `.security/access-state.json` holds
  their hashes alongside the other access credentials. A disabled creator
  cannot authenticate with a token they created.
- The browser uses `/api/auth` for a networked monolith session. When that
  endpoint is absent or reports `local`, the existing standalone Task Server
  Studio sign-in remains the frontend's auth path.
- Scripts send an API token as `Authorization: Bearer` in the networked
  profile. The task-api reference scripts accept `TASKBOARD_URL` for the HTTPS
  origin and read the secret only from `~/.config/agent-studio/operator-token`
  with owner-only permissions. They refuse a file that group or others can
  access (`token-file-permissions`), the retired `AGENT_STUDIO_API_TOKEN`
  variable (`token-environment-refused`, no fallback), and a token on the
  command line (`token-argument-refused`), and redact the token from their
  output. `X-Client-Id` remains attribution only. API tokens cannot call access administration, versioned
  Task Server, Runner service, or SignalR routes. A viewer token cannot mutate.
  API tokens are service accounts and pass the same named-permission check.
  Routes without a project address, including workspace timelines,
  expensive-jobs lists, and screenshots, require the `*` project grant. A
  `?project=` query cannot turn a workspace route into a project route.
- `GET /api/operator/batch-triage` (operator-agent-level OP-4) is a
  `project.read` route without a project address. Unlike the other such
  routes it does not need the `*` grant: the middleware defers the project
  check to the handler, as for `/api/tasks`. Operator and viewer tokens,
  operator sessions and signed-in users may read it. The handler lists only the
  projects the principal may read, so a project-scoped token sees its own
  batch gate flights, members, pending pushes and queue stalls and nothing of
  other projects. It reads only; the per-project batch gate writes keep their
  own `project.runs.operate` check. See the
  [operator API reference](../operator-api.md#batch-triage).

The [operator log and attention routes](../operator-api.md#operator-log-and-card-attention)
use `project.read` for log reads and `project.cards.write` for log and lease
writes, with project scope checked by the handler. Only an Owner may append an
installation-wide (`*`) entry. Operator API-token card writes
require an active 10-minute attention lease and `If-Match` card revision; a
stale revision is refused with 412. Owner card actions end the operator lease
and record a handoff. Token-shaped text is redacted before the Task Server
persists it. Operator sessions use T1 `operator-log.append` and
`card.attention` grants for the two write routes. Their card writes continue
through the SM-4 standing-grant and SM-5 Owner-approval policy.
In the standalone profile, Studio forwards log reads and appends to the Task
Server's `/api/v1/studio/operator-log` route with `tasks:read` and
`tasks:write` scopes respectively.

### Deploy and restart preflight (OP-6)

The [operator preflight routes](../operator-api.md#deploy-and-restart-preflight)
check all configured projects for pending integration pushes, publishing
flights, and cards with a running commit step. A blocker returns HTTP 409 with
a stable code. The deploy plan rechecks these facts and gives the Task Server,
readiness, Engine, and hosts an ordered, expiring update window after drain.
Only an installation-wide reader may see or use the result. An override is a
T2 operation: SM-5 opens an exact-request approval for an operator session,
the Owner decides it in Studio after step-up, and the session may redeem it
once. Read and plan routes do not accept an override flag. No route here
executes host updates over SSH.

The Task Server rejects an Engine or Agent Host whose protocol exceeds its
current protocol before registration or claim, and records
`protocol.startup-refused` in the operator feed with the client and server
versions. The Engine and Agent Host also inspect the returned server version
and refuse startup if an older Task Server incorrectly says it is compatible.
- A Runner never receives a human password or session cookie.

#### Operator chat readiness read

`GET /api/runner/{contextKey}/orchestrator-chat` and the legacy project form
return `executionReadiness` alongside the transcript. The read reports whether
the configured Runner is polling and advertises a fresh Codex CLI and login;
it returns a reason code without exposing credentials. It grants no execution
authority. The browser disables chat submission when the read says the Runner
cannot execute. The POST route retains its server-side placement refusal.

### Rights model: role bindings per scope (IP-8)

The networked profile authorizes every human and service-account request
through role bindings (Dossier integrierte-plattform §9.5, decision IP-D9 A).
A binding is a principal (user, group, or service account) times a role times
a scope (the workspace, one project, or one environment of one project). The
effective permission set is the union of a principal's bindings, direct and
through its groups. Code: `backend/Features/Security/Iam/`.

Each role grant must supply `scope.kind` as `workspace`, `project`, or
`environment`. For example, `POST /api/auth/iam/bindings` with
`{"scope":{"project":"alpha"}}` and an otherwise valid binding returns 400.
Choose `{"kind":"project","project":"alpha"}` for that project alone.
Studio reads the person's current groups after resolving the request target.
While a person is disabled, `GET /api/auth/iam/check` reports `allowed: false`
for permissions that would require a direct or group binding. Enabling the
account restores the bindings it still holds.

| Role | Bindable at | Holds |
|---|---|---|
| Owner | workspace | every permission; break-glass role, the only one with `access.read`, `access.manage`, and `workspace.administer` |
| Admin | workspace, project | settings, operation, production deploy and approval, `secrets.write`, card overrides (`project.cards.override`) |
| Developer | workspace, project, environment | cards, runs, chats, documents, magazine articles, non-production deploys, the Human Review decision (`project.cards.review`) |
| Operator agent (`operator-agent`) | workspace, project; service accounts only | the operator surface: reads, cards, runs, batch gate, review step models (`project.pipeline.write`), installation operation reads, stage deploys, the security view (`security.posture.read`), magazine publishing (`magazine.write`) |
| Product (`contributor`) | project | cards and chat, narrowed further by the Product allowlist |
| Reviewer (`reviewer`) | workspace, project; users only | reads and `project.cards.review`: accepts a Human Review card or sends it back with a note; see [Who reviews cards](#who-reviews-cards-the-reviewer-role-agt-3670) |
| Viewer | workspace, project, environment | reads, secret metadata included |
| Approver | workspace, project, environment | `environment.production.deploy.approve` and reads |

Every role reads the magazines it can see (`magazine.read`); Owner, Admin,
Developer and Operator agent also publish (`magazine.write`). The
installation and workspace magazines take writes only through a workspace
binding ([magazine domain](../../system/domains/magazine.md#access)).

Destructive project removal (`DELETE /api/projects/{projId}`) requires
`workspace.administer`. Routine project settings updates continue to require
`project.settings.write`; a project Admin cannot delete project storage.
The DELETE request must carry a JSON body with `confirmation` equal to the
exact project id and a nonblank `reason` of at most 1000 characters. Missing
or incorrect confirmation returns 400. Active coding or review work returns
409 `project-delete-active-work` before previews, storage, WatchPaths or the
registry are changed. Drain that work before retrying. Accepted deletion
permanently removes the project's tasks, logs and results; retain any needed
evidence first. The control-plane audit records the authenticated actor,
project id, written reason and deletion outcome outside project storage.
Existing API-token scope limits and Owner-only floors remain in force.

For human users, factor enrollment follows effective permissions from direct
and group bindings. Any role granting `project.runs.operate`,
`environment.deploy`, production deployment or approval, `secrets.*`, or
`access.*` requires enrollment. This currently covers Owner, Admin, Developer,
Approver, and Viewer. Product can enroll voluntarily; if it does, every
subsequent password sign-in verifies the factor. Operator agent is a service
account role and does not use human sign-in.

- Every route declares one named permission, such as `project.cards.write`,
  `environment.production.deploy.approve`, `secrets.write`, or
  `secrets.resolve`: explicitly with `RequirePermission(...)` (or
  `RequirePermissions(read, write)` for the Task Server proxy
  `/api/v1/{**path}`: `workspace.read` and `workspace.operate`) or through one
  rule of `RoutePermissionCatalog`. `RoutePermissionInventoryTests` fails for
  any mapped route without a declaration, in the local, networked, and
  standalone-Task-Server host profiles. The middleware refuses an undeclared
  route with `permission-undeclared`; a method mismatch keeps its 405.
- The route decides the addressed project as before, read from the matched
  route pattern: a literal segment after `/api/tasks/` names no task, so the
  board (`/api/tasks/grouped`, also `/api/v1/studio/board`),
  `code-review/defaults`, and `commit-owner/{sha}` are unaddressed reads and
  `DELETE /api/tasks/orphan-folder` is workspace-wide (`workspace.operate`).
  `/api/analysis/{project}`, `/api/drift/{project}`, `/api/supervisor/{project}`,
  `/api/bus/{project}`, and `/api/runtime/{project}` address that project. A
  supervisor `cancel-run` or `force-fail` refuses (404 `job-not-in-project`,
  no intervention record) a job id that is not a card of the route project,
  because the intervention stops the run its job id names anywhere. The
  workspace health overview `/api/environment/health` lists only environments
  of projects the caller's bindings grant the read on. A binding covers a
  project route when its scope is the workspace or that project; workspace-wide
  routes need a workspace binding. Unaddressed reads accept any binding because
  their handlers filter per project. Unaddressed writes need a workspace
  binding, except task creation, reorder, batch-move, and the title and prompt
  helpers, whose handlers check the route's permission for every project they
  touch (`ProjectAccessAuthorization.AllowsTasks(context, projects,
  permission)`). Decision receipt lists filter by `project.read`; recording an
  operator intent also requires `project.runs.operate` on the receipt's own
  project. An environment binding grants its environment-level
  permissions in that environment and read access to the project.
- Moving a card to another project checks `project.cards.write` on both the
  source and destination. A Product binding in the destination cannot perform
  the move. A workspace binding still admits an unresolved card address so
  the handler can return 404; a project-only binding does not gain access to
  an unresolved address. Task ids and keys are resolved from resident card
  facts without waiting for a workspace scan. A scoped request must have the
  required permission in every project whose card matches the supplied id or
  key, including when a query names one project. Workspace-only bindings can
  be decided without a task lookup, except a card write by a principal whose
  strongest role is `operator-agent`: it resolves the card's project like an
  API token does, so an operator agent bound on the workspace writes cards as
  project-addressed requests (ES-2). New ids and keys are reserved across the
  workspace, and a move that would rename a card to a conflicting identity is
  refused.
- Hub project groups and conversation subscriptions use the current role
  bindings for `project.read`. The unscoped live-event group requires a
  workspace binding. Reading one `/api/v1/reviews/attempts/{id}` result also
  checks `project.read` against the attempt's card project and returns 404
  outside that scope. Canonical and legacy task keys resolve the project from
  the registry; bare task ids use the published task index. A workspace
  binding can read the attempt even after its card folder is removed. The older `/api/attempts/tasks/{key}`,
  `/api/attempts/runs/{id}`, and `/api/attempts/reviews/{id}` reads require
  `workspace.operate`, because their handlers do not resolve a project.
- Filesystem-layer snapshots accept a host folder path and can refresh a
  snapshot in that folder. Their routes require the Owner's
  `workspace.administer` permission. Managing installation secret backends
  also requires `workspace.administer`; deploy-job artifact reads require a
  Runner service credential. Hosted-volume reads require `project.read` on
  their project; schedule, backup, and restore require
  `environment.production.deploy` on the declared environment.
- Installation-wide prompt overrides, client identities, watcher and crash
  recovery records, workspace summary and quota records, and git telemetry
  require `workspace.operate`. Project-scoped bindings alone do not admit
  these unfiltered collections. Parked cards, pickup holds, and workspace
  screenshots remain available with `workspace.read`; their handlers filter
  entries by the caller's project bindings before returning them.
- Project quota snapshots under `/api/workspaces/{workspace}/projects/{project}/quota`
  and the global auto-review status require `workspace.operate`, because their
  responses are not project-filtered. Host execution infrastructure, agent-rule
  paths, ad-hoc usage, admin configuration, acceptance-rail counts, and
  integration-bounce metrics are workspace operator reads.
  Wiki search and steering-doc reads skip links in every path segment so a
  repository link cannot disclose a file outside that repository. Streamed
  global search visits only repositories the caller can read.
- CLI usage, transcripts, working memory, and session state require
  `workspace.operate`. The static catalogues, model list, maintenance model,
  effective mode, and quota strip reads use `workspace.read`. Quota refresh
  writes still require `workspace.operate`. Scoped quota reads omit raw CLI
  samples, which may include an account address. The interactive CLI `_probe` is
  mapped only in the local profile. A pipeline catalogue request with `projectName` checks
  `project.read` for that project before reading its settings.
- When `TaskServer:BaseUrl` is configured, `/api/v1` reads pass through the
  standalone proxy under its workspace permission. The proxy does not filter
  Task Server responses by project. The networked Studio stack leaves that
  setting unset; deployments that enable it must treat the proxy as a
  workspace-wide surface.
- Wiki and security document paths reject symbolic links at every segment
  beneath the project root, including the document itself.
- Environment scopes name the environment kind of the project's declarations
  (`docs/deployments/environments/*.json`): `stage`, `production`, or
  `other`, never an environment id. Releases address `stage`, promotions and
  the card release flag address `production`, and a rollback resolves its
  `environmentId` to the kind of that declaration (an undeclared id resolves
  to no environment, so only workspace and project bindings grant it). The
  deployment-request route reads `environmentId` from the JSON body and
  requires `environment.deploy` on that declared environment in both the
  route permission check and the handler's scope check. A stage binding cannot
  request a deployment to another environment. The store refuses any other
  environment key with `invalid-scope`.
- Deployment status, release, deployment, log, and audit reads require
  `project.read`. Editing a release note
  (`PUT /api/projects/{project}/deploy/releases/{id}/notes/{cardKey}`) requires
  `project.docs.write`, since notes are product copy. Deployment actions
  require a deploy permission. Production
  approve and reject routes require `environment.production.deploy.approve`;
  a human Approver bound at the workspace, project, or production environment
  may decide in scope. Service accounts cannot approve. The deployment
  lifecycle still checks the approval when it processes the decision.
  Deployment intervention requires `environment.production.deploy` for the
  production environment. Batch gate queue-stall release and review
  observation writes require `project.runs.operate`; recording operator
  candidate verification additionally requires a human Admin or Owner and
  `workspace.operate` on the workspace.
- Runbook definitions, runs, and logs require `project.read`. Requesting a
  run requires `environment.deploy` for the declared environment named in the
  route. Approving or rejecting a protected run requires
  `environment.production.deploy.approve`; service accounts cannot approve.
- The deployment card matrix requires `workspace.read` and filters project
  rows. Run targets use Runner credentials with the deploy scope for desired
  and observed state, and the handler checks the enrolled host id. Stopping
  an environment or confirming its removal from a run target requires
  `environment.production.deploy` on the environment's declared key.
- Application telemetry queries and ingest-token lists require `project.read`.
  Issuing or revoking an ingest token requires `project.settings.write` for
  that project. OTLP intake authenticates the ingest token itself and grants
  no Studio session or service-account access without one.
- Workspace secret metadata requires `secrets.read` on the workspace.
  `/api/secrets` and `/api/secrets/audit` filter each entry by its actual
  workspace, project, or declared environment scope. A service account with
  `secrets.write` may manage secrets in scope; records and audit entries name
  it as `service-account:<id>`. Project environment secret-binding reads and
  writes require `secrets.read` and `secrets.write` at that environment scope.
- Requests never authorize through the stored legacy fields. After the
  permission decision the middleware gives the handler a projected principal
  for this request: `role` is the strongest role among the workspace and
  project bindings that grant the route's permission on the addressed
  project(s) (Admin and Developer appear as `operator`, Approver and Reviewer
  as `viewer`),
  and `projects` are the projects where the route's permission holds. An
  environment binding ranks as its role only for a request in its own
  environment and as Viewer elsewhere. A user who is Product in one project
  and Developer in another project, or Developer of one of its environments,
  therefore meets the Product lane rules in the first.
- A scoped task request checks every card that its id, key, or legacy 128-byte
  id prefix can name, including a card selected by `watchPath`. The detail
  handler checks the resolved card's project again. Create refuses an id that
  shadows a foreign task or uses another project's short-code key pattern;
  generated keys skip occupied identities. These checks use resident task
  facts and create reservations without waiting for a workspace scan on a
  warm request.
- Operator authority belongs to Admin and Owner. An `operatorOverride`
  completion needs Admin or Owner on the card's project (else 403
  `operator-authority-required`), and a decision card for `role:operator`
  accepts Admin and Owner only. Developer acts as `operator` for the other
  handler checks but decides a card only as `role:developer`. The Task Server proxy forwards `owner` for
  the Owner, `operator` only with `workspace.operate` on the workspace, and
  `viewer` otherwise.
- **Tightening for legacy operators.** `workspace.settings.write` and
  `workspace.operate` are workspace-level permissions. A legacy operator with
  a project list becomes Admin of those projects and keeps every project
  permission there, but can no longer change workspace, model, quota, prompt,
  or tag settings, create projects, or operate the installation (Task Server
  management, hosts, sweeps, recovery). The same holds for unaddressed writes
  in general. Give such a user Admin on the workspace to restore it. Only
  the Owner reads or manages access, as before the rights model.
- Quota admission for the Task Server and Runner declares `runner.service`;
  its dedicated service credential or Runner claim check still applies.
  Reading quota audit or changing quotas requires `workspace.administer` and
  the Owner handler check. Service accounts do not satisfy that Owner check.
- Service accounts are non-human principals with their own bearer tokens
  (`sat.` prefix), stored as hashes with expiry (default 90 days, at most one
  year), last use, and revocation. They need no CSRF token, can hold Admin,
  Developer, or Viewer, never hold a production approval, and need a
  workspace binding on unaddressed routes. They never call access
  administration or the versioned `/api/v1` plane. Handlers, audit records,
  and card timelines all see them as the one non-human actor
  `service-account:<id>`, which is also the actor of rollbacks and
  moves they trigger. Because that actor is not `human:`, a lane move by a
  service account or API token no longer counts as an operator requeue out of
  a decision lane or as an operator lane verdict, as a human operator's move
  does; the automated review path treats it like any other non-human
  transition. Runners and the engine keep their enrollment credentials and
  Runner scopes.
- API tokens (AGT-3186) are service accounts with one `api.` token, created
  under `/api/auth/api-tokens` with Operator agent (`operator`) or Viewer
  bindings for the requested projects. Disabling the creating user disables use
  of the token. The deploy service has two exceptions. An operator
  token with the workspace grant (`*`) may submit attempts and historical
  imports to the [deploy record routes](../deploy-records.md), and may
  ask about a [new version of Studio](../studio-versions.md#routes) and turn on
  its hold. It may also read the texts for a message about that version and
  store the message. Only the
  installation Owner can turn it off, or refuse or start a version. All other
  installation-wide writes retain the API-token restriction.
- The `operator-agent` role (Dossier operator-agent-level, OP-1, decision
  OA-D4 B) holds exactly the operator surface: `workspace.read`,
  `project.read`, `project.cards.write` (create, title, lane moves and
  acceptance), `project.runs.operate` (continue and steer rounds, batch gate
  eject and close-now), `project.pipeline.write` (`PUT
  /api/projects/{project}/pipeline-step`, review step models),
  `workspace.operate` for reads such as `/api/watcher/*`, and
  `environment.deploy` (stage releases of gate-verified commits). It holds no
  `secrets.read`, `secrets.write`, or `secrets.resolve`, no production deploy
  or approval, no access permission, no `workspace.settings.write` or
  `workspace.administer`, and no `project.settings.write`. Only service
  accounts take it. A principal whose strongest granting role is
  `operator-agent` can use its workspace binding for installation-wide reads
  and, with the operator API token described above, deploy history reporting and the hold. Its card writes resolve the
  card's project even through a workspace binding, so they are
  project-addressed and not refused as installation-wide. It does not hold
  operator authority: the operator decider of a decision card stays with Admin
  and Owner. It does not hold `project.cards.override` either; see
  [Card overrides](#card-overrides-as-a-permission-es-2). `POST /api/runner/secrets/resolve`
  answers 403 `secret-resolve-denied` to any service-account bearer.
  `GET /api/quota/admission/{project}` stays a Task Server and Runner claim
  route that no session or token reads; operator tokens read quota through
  `/api/cli/quota` and `/api/cli/quota/model-routes`.
  `GET /api/operator/capacity` combines cached per-CLI quota with active
  fallback, quota-wait, and routing-pin records. It requires `project.read`,
  filters card and pin records to readable projects, and removes raw CLI
  samples for a caller without installation-wide `workspace.operate`. Such a
  caller never starts a quota probe. `GET /api/operator/now` has the same
  permission and project filter; it leaves host, server load and subscription
  facts out for such a caller. `GET /api/operator/cards/{key}/brief` requires
  `project.read` on the project of the card, like the card detail, and does not
  name cards of other projects that the caller cannot read.
- Secret routes (AGT-3222) declare `secrets.read` for metadata reads and
  `secrets.write` for put, rotate, revoke, and delete, at the workspace
  (`/api/secrets/workspace`, which needs a workspace binding), project
  (`/api/projects/{project}/secrets`), or environment scope
  (`/api/projects/{project}/environments/{environment}/secrets`, whose
  environment id resolves to its kind like a rollback). No human route returns
  a value (write without read, IP-D8 A): `POST /api/runner/secrets/resolve`
  accepts only a Runner credential bound to a live lease (`runner.service`).
  `secrets.resolve` is declared for workload identities and grants no route
  yet.
- Migration: loading an older access state migrates a copy and replaces the
  live state only after a backup and the save succeed. Each migration writes
  its own backup `.security/access-state.v<from>.<UTC timestamp>.json`; older
  backups stay untouched. From version 0, owner becomes Owner on the
  workspace, operator becomes Admin, viewer stays Viewer, the Product role
  becomes Product per assigned project plus Approver on the `production`
  environment of each production-approval project, and the `*` entry becomes
  the workspace scope. An operator or viewer with an empty project list held
  no project and receives no binding. API tokens become service accounts that
  keep their token id and secret hash, so existing `api.` secrets keep
  working. Sessions, runners, enrollments, and invitations are unchanged. A
  single-user installation migrates its owner and needs no setup; a fresh
  bootstrap binds the first owner directly. Version 3 (OP-1) rebinds every
  Admin binding of an API-token service account to `operator-agent` in the
  same scope and writes one `api-token.role-migration` entry per token to
  `.security/iam-audit.jsonl` (token id, from and to role, bindings). Legacy
  operator tokens from version 0 or 1 bind `operator-agent` directly and get
  the same entry. Service accounts created in the Access area keep their
  bindings. A networked server loads the state at start, so the migration
  and its audit entries run before the first request. A state file that
  cannot be opened (permissions, disk errors) is logged and does not stop the
  start, and every request that reads it answers 500 until the file is
  repaired. An empty or unreadable file starts from a last good copy, or stops
  the start; see "Durable state and last good copies" below. An older binary does not know the role and grants such a token
  nothing until it is upgraded again.
- Durable state and last good copies (AGT-5348): `access-state.json` and the
  other state files of `.security` are replaced with `DurableFile` (temp file
  flushed to the disk, one rename, folder flush on Linux), so a power loss
  leaves the old or the new version. After every save the store writes a copy
  `.security/access-state.good-<UTC>.json` (mode 600) when the newest copy is
  an hour old, and keeps the newest `Security:StateCopies:Keep` copies
  (default 24). Root key rotation rewraps the copies like the live file. At
  start, and on the first read, an empty or unreadable `access-state.json` is
  kept as `access-state.json.damaged-<UTC>`, the newest readable copy is
  loaded, and every browser session, operator session, open approval, open
  terminal sign-in and open break-glass window of the copy that is older than
  the damaged file is ended. Studio writes an `access-state.restore` entry to
  `iam-audit.jsonl` and the audit chain, logs the restore, and keeps
  `.security/recovery-notice.access-state.json`, which shows the Needs you
  item "Access state restored from a copy" (`audit.alert`, code
  `access-state-restored`) until the Owner dismisses it. Changes made after
  the copy (users, bindings, tokens, runners) are lost and must be checked.
  Without a readable copy nothing is written: the start stops with one
  message that names the file, and every later read refuses the same way, so
  a damaged file never becomes an empty state. An unclaimed Runner claim poll
  (every two seconds per host) no longer saves the file; its last-seen time
  and slot counts are saved by the 30-second last-seen flush, while a claim
  and a finished retirement are saved at once.
- Each user record keeps `role`, `projects`, and `productionApprovalProjects`
  as a downgrade-safe summary: only Admin is summarized as `operator` (with
  the Admin projects), Product as `contributor`, everything else as `viewer`,
  and a user without bindings as a viewer of no project. **Downgrade:** an
  older binary reads only this summary and drops role bindings, groups, and
  service accounts (API tokens included) the first time it saves the file;
  restore the migration backup to return to the old state. A later upgrade
  migrates again from that summary, so bindings, groups, and service accounts
  made under the rights model would be lost. Before a downgrade, copy the
  current `.security/access-state.json` (version 3) aside; before upgrading
  again, restore that copy.
- The legacy user endpoint keeps working: `PUT /api/auth/users/{id}` renames
  or disables without touching bindings when `role`, `projects`, and
  production approvals equal the current summary. A real role change replaces
  the user's direct bindings and keeps group bindings; it returns 409
  `bindings-managed` when the direct bindings cannot be expressed as a legacy
  role (for example Developer or Approver). Invitations accept explicit
  `bindings`. Validation runs on a copy; a refused update changes nothing.
- Access administration lives under `/api/auth/iam` and in Studio under
  Settings → Access, which also lists API tokens, runner enrollments, and
  runners. The store refuses any change that would leave the installation
  without an active Owner or that removes the acting Owner's own Owner role.
  With a standalone Task Server the Studio's accounts are the Task Server's;
  this area then reports that and manages nothing.
- `.security/iam-audit.jsonl` records every binding, group, membership,
  service-account, token, and legacy role change with the acting user and the
  time, append-only.

### Who reviews cards: the Reviewer role (AGT-3670)

Decision: a person who reviews deliveries gets the **Reviewer** role
(`reviewer`). Product is not extended. The second user playthrough (AGT-3646,
finding B4) showed that no role fitted: Approver approves production releases
and reads cards only, and Product writes cards, may only accept, and cannot
send a card back. Considered options:

- **A, chosen: a new Reviewer role.** It reads what a Viewer reads, secret
  metadata excluded (`workspace.read`, `project.read`), and holds one write,
  `project.cards.review`. It creates and edits no card, moves no lane except
  through the review decision, and has no run controls, chat, or documents.
- **B, rejected: extend Product.** Product would keep card creation and
  editing, so the person who judges a delivery could also rewrite its brief.
  The Product allowlist would also have to admit a lane move out of Human
  Review to Ready, which every other Product rule refuses.

The invite form shows the role with the sentence "Reviews and accepts cards
in Human Review. For people who check deliveries: they read the card and its
review, accept it, or send it back with a note for the next run. Cannot
create cards or control runs." (`IamRoles.ReviewerDescription`).

- `project.cards.review` is held by Reviewer, Developer, Admin, and Owner.
  Exactly two routes declare it:
  `POST /api/tasks/{jobId}/human-review/accept` (optional `note`) and
  `POST /api/tasks/{jobId}/human-review/send-back` (required `note`, at most
  4000 characters). Both answer 409 `not-in-human-review` for a card in any
  other lane; the lane is checked again under the claim gate, so a decision
  never lands on a card that has meanwhile moved.
- Accept runs the operator move to Accepted with every completion check of
  that move (content verdict, integration, batch gate). Send back queues the
  note through the Continue path: the follow-up prompt names the reviewer and
  quotes the note, `pending-intent.json` keeps it for the next run (local
  pickup or a remote runner's run spec), `prompt.md` gets the continuation
  note, and the card moves to the top of Ready. From Human Review a follow-up
  never starts a process, so the reviewer gains no run control.
- Each decision appends a `human_review_decided` row to the card timeline
  (actor `human:<display name>`, `details.decision` `accept` or `send-back`,
  `details.note`) and one entry to the control-plane audit, stream `review`,
  operation `card.review.accept` or `card.review.send-back`, actor
  `human:<user id>`, the card as target, and the SHA-256 of the note as
  parameter digest. The note text itself stays on the card.
- A Reviewer projects as `viewer` for handler checks. The middleware lets a
  viewer projection through only for the two permissions that only Approver
  and Reviewer add: `environment.production.deploy.approve` and
  `project.cards.review`. The persisted legacy summary is `viewer`, so an
  older binary keeps a Reviewer read-only. A Reviewer binding is not
  representable as a legacy role, so the legacy user PUT answers 409
  `bindings-managed` for it.
- The signed-in user's own `/api/auth/status` and `/api/auth/session` carry
  `user.reviewerProjects`: the projects (display names, `*` for a workspace
  binding) where the user is Reviewer and holds no `project.cards.write`.
  There the first panel of Overview offers the decision on a Human Review card
  (Accept, and Send back with a text) and the Studio hides
  the lane, run, edit, and delete controls the server would refuse. A user
  who also writes cards in a project keeps the normal controls there.
- Product keeps its rules: it accepts but does not send back. The standalone
  Task Server keeps its own legacy roles and has no Reviewer yet.
- Coverage: `backend.Tests/HumanReviewDecisionTests.cs` and the
  `networked-https` Playwright profile,
  `frontend/e2e/security/reviewer-role.networked-https.spec.ts`.

### Operator agent identity (security model SM-1)

The operator agent, the interactive coding agent session the Owner runs to
operate Studio, has its own identity instead of acting through the Owner's
account ([security model Dossier](../../security-model/index.html), decisions
D1, D4, and D11).

- The principal kind `operator-agent` is built on the service-account model:
  a service account of origin `operator-agent` (id `opa_*`) with role bindings
  like any service account, but no `sat.*` token. Its credentials are child
  sessions. The Owner creates the agent and starts each session in Settings →
  Access → Operator agents (`/api/auth/iam/operator-agents`), or confirms a
  terminal sign-in that `studio-op login` started (ES-3, below).
- Each session receives its own `oas.*` bearer, returned once and stored only
  as a hash. The unbound Settings path lasts 1 to 8 hours (default 8), and
  only an active Owner starts or renews it. Bound terminal sessions use the
  chosen lifetime and device-signed hourly key renewal of ES-6;
  disabling the agent revokes every session. A session also stops working when
  the Owner who started it is no longer an active Owner.
- Every request made with a session token, every control plane audit entry it
  causes, and every card timeline event written during it carries the actor
  `operator-agent:<id>/session:<sid>` and `delegatedBy: human:<owner id>`. The
  middleware opens an ambient operator scope for the request, so a handler
  that passes another actor still writes the session as actor; a non-human
  actor the handler named is kept as `reportedActor`. Queued batch moves keep
  the scope. The Owner never appears as the actor of a session's action.
- A session token is refused (403) on every `/api/auth/*` route (access
  administration, role bindings, standing grants, and the audit view
  and verification), on the versioned Task Server plane `/api/v1/*`, and on any
  route that needs `access.*`, `workspace.administer`, or `secrets.resolve`,
  whatever its bindings say. The standalone Task Server has no operator
  principal; operator sessions act only through the Studio API.
- The operator agent runs on the Owner's machine under its own OS user,
  without the Owner's SSH agent, keys, or credential files (D11). See the
  [operator agent setup guide](../setup/operator-agent.md).

### Proof-of-possession binding (ES-4)

Decisions ES-D3 B2 and ES-D4 A: every terminal sign-in binds its `oas.*`
session to the fresh P-256 session key held only in `studio-op agent` memory.
ES-5 adds hardware certification of that session key. The old Settings
path alone issues unbound sessions; their rows say **Unbound**, while terminal
session rows show the verified binding kind. Existing terminal sessions need a new login
because their former disk keys are no longer used.

The access middleware validates [RFC 9449](https://www.rfc-editor.org/rfc/rfc9449.html)
compact JWS proofs before route exemptions, cookie fallback and authorization:
`typ: dpop+jwt`, `alg: ES256`, a public EC P-256 `jwk` matching the recorded
RFC 7638 thumbprint, the ES256 signature, exact `htm`, normalized `htu` without
query or fragment, `iat` within 60 seconds in either direction, a nonempty
`jti` and `ath` (base64url SHA-256 of the session token). It reconstructs the
public URI from the scheme and host resolved by trusted-proxy middleware and
the original escaped request path, including a deployment prefix. It never
trusts raw forwarded headers. A 100,000-entry process-local replay cache keeps
each key/jti pair for five minutes; at capacity it refuses new proofs rather
than evicting live entries. A restart loses the cache, so a captured proof may
be reused inside its remaining timestamp acceptance window after a restart. This slice
assumes one control-plane API process. The optional server nonce is omitted.

Refusals are 401 with `dpop-required`, `dpop-invalid`, `dpop-replayed`,
`dpop-stale` or `dpop-key-mismatch`. They enter the operator bearer audit stream
and count as refused bearer requests in the installation Security view. The
anonymous sign-in poll also requires a proof by its start key; for that proof,
`ath` hashes the poll handle instead of a session token. A stolen poll handle
cannot collect the confirmed session.

Login starts the resident signer as the agent's OS user. POSIX uses a fresh
socket in a mode-700 temporary directory, with socket mode 600. Windows uses
an explicit named-pipe ACL containing only the current user's SID, through
`agent-pipe.ps1` and Windows PowerShell. The private key is never exported or
written by the signer. Only public metadata (endpoint, token hash, thumbprint)
is saved in `operator-session-agent.json`; `operator-session` remains mode
600. Commands, reconnects and event streams ask the resident for a new proof;
redirects are refused. Missing signing state sends no proof and receives the
server's `dpop-required` answer. Copying the session file grants no signing key.

The resident stops after failed login, at session expiry, on a signed request's
401, or within a five-second monitor interval after the session file is removed,
replaced or the server reports revocation. The monitor uses the same signed
read route and grants no authority during a network outage. A denied second
login preserves the previous session and resident. Memory keys change on each
login, so memory-only sign-ins appear as new devices. ES-5 hardware keys
provide persistent identity across fresh session keys. Same-user or root process access remains outside this
binding's protection, as the Dossier states.

### Hardware device certification (ES-5)

Decisions ES-D3 B2 (hardware part) and ES-D4 A, amended by the operator on
26 November 2026: hardware providers are **not yet verified on real hardware**
and off by default on every platform. The default is the tested software memory
key. Explicit per-platform `hardwareDeviceKeys` settings in `studio-op.json`
(`win32`, `darwin`, `linux`, literal JSON `true`) opt in to that platform only.
Confirmation, device and session labels mark hardware as not yet verified on real
hardware. Provider opening, signing or certification verification failures fall
back to memory binding with one clear login note and sign-in continues.
`studio-op` supports Windows
TPM through the per-user Microsoft Platform Crypto Provider, macOS Secure
Enclave through the bundled Swift helper, or Linux TPM through the OpenSSL
`tpm2` provider backed by `tpm2-tss`. All use P-256 and non-exportable private
keys. Windows stores a per-user named signing key with export policy None;
macOS and Linux store only device-wrapped blobs in the agent config directory
with mode 600. Missing hardware, helper, permission or signing capability
produces a clear note and the memory-key path. There is no persistent software
private-key fallback. [Platform setup and verification](../setup/operator-agent.md#hardware-device-keys-es-5).

After start, before displaying the confirmation code, login sends one DPoP-signed
poll containing `certification: { publicKey, bindingKind, issuedAt, signature }`.
`bindingKind` is `tpm` or `secure-enclave`; `issuedAt` is Unix seconds and
`signature` is ES256/SHA-256 in base64url IEEE P1363 format. The signed UTF-8
statement has no trailing newline:

```text
studio-op-device-certification-v1
<session-key RFC 7638 thumbprint>
<server sign-in id>
<issuedAt in decimal>
```

Studio accepts the certification once, only while pending, verifies the P-256
signature and a 60-second timestamp window, and compares the signing key's
thumbprint and binding kind with the chosen agent's device records. A valid
new key is unknown until the Owner confirms it. A failed signature, stale
statement, different sign-in or different session key makes the device unknown
and memory-bound. Repeated certification or certification after confirmation
answers 409 `device-certification-used`. The poll remains protected by ES-4
DPoP, including when the certification fails. The bound session thumbprint
continues to identify the memory session key; its separate device thumbprint
identifies the persistent hardware key. Forget device ends all sessions tied
to that device key, across session-key rotations.
When Studio returns memory binding, the resident signs renewals with the
initial memory key. Both the terminal status and renewal HTTP responses are
marked `no-store`.

The confirmation page shows binding kind and the hardware key thumbprint when
present; the session row shows binding kind and its enforced session thumbprint.
Known device rows retain the persistent thumbprint. Confirm and device-certify
audit entries record binding kind and device thumbprint; poll collection returns
the session binding kind. These are device-key possession checks, not remote
manufacturer attestation: the platform provider reports its kind. Same-user
and root access remain outside this boundary. Memory fallback remains allowed;
ES-6 adds hourly recertification and lifetime limits; see the chosen lifetime section below.

Platform references: [Microsoft CNG creation parameters](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.cngkeycreationparameters),
[Apple Secure Enclave](https://developer.apple.com/documentation/security/protecting-keys-with-the-secure-enclave),
and [tpm2-openssl key operations](https://github.com/tpm2-software/tpm2-openssl/blob/master/docs/keys.md).

### Terminal sign-in confirmed with step-up (ES-3)

An operator session can reach the agent's terminal without the Owner copying a
bearer ([elevated session Dossier](../../operator-elevated-session/index.html),
decision ES-D2 option S2, extended by ES-D5 L2 for the chosen lifetime in ES-6). It follows the device
authorization pattern (RFC 8628) with a Studio step-up as the confirmation.

- **Start.** `POST /api/auth/operator-sign-in` is anonymous. It takes the
  device's public key as a JWK (EC P-256, no private member), a device label
  (1 to 64 printable characters), the operator agent the terminal asks for (id
  or name, optional) and the requested elevated action classes
  (`cards.accept-override`, `cards.archive-override`, `project.testing`;
  anything else is refused with `action-class-unknown`). The body is bounded to
  4 KiB before binding. Studio answers a user code of eight characters from the
  RFC 8628 consonant alphabet (`BCDFGHJKLMNPQRSTVWXZ`, shown as `XXXX-XXXX`),
  valid 10 minutes and once, the confirmation page `#/terminal-sign-in` and the
  link with the code, a poll handle (`osp.*`) and an interval of 5 seconds. The
  start does not reveal whether the named agent exists. Starts are throttled to
  10 per client address (IPv6 per /64) within 15 minutes
  (`Security:OperatorSignIn:MaxStartsPerAddress`), at most 100 sign-ins wait at
  once (`Security:OperatorSignIn:MaxOpen`), and a pending out-of-band kill
  refuses every start. Studio keeps only hashes of the code and the poll handle.
- **Poll.** `POST /api/auth/operator-sign-in/poll` with the poll handle answers
  `pending`, `slow-down` (a poll sooner than the interval; the interval grows by
  5 seconds), `denied`, `expired`, or once `session` with the `oas.*` bearer,
  the actor, the delegating Owner, the expiry, the confirmed classes and the
  key thumbprint. A second poll after that answers `expired`. An unknown handle
  answers 404 `signin-not-found`.
- **Confirm.** The page **Confirm terminal sign-in** in Studio
  (`#/terminal-sign-in`, or the link with `?code=`) needs a signed-in browser
  session; signing in first keeps the link. It shows code entry, or the link's
  code with an explicit "This code is on my terminal now" tick that Confirm
  requires; the device label; whether the key thumbprint is already known for
  the chosen agent; the requesting address and whether it is on the browser's
  network (same address, or the same /64); the requested classes, which the
  Owner can remove but never add (`action-class-not-requested`); the operator
  agent (preselected from the request); and the allowed lifetimes of ES-6
  (7 days by default, clamped to role, agent and binding limits). Unknown device and another network together raise a warning to
  deny a sign-in the Owner did not start. Lookup, confirm and deny
  (`/api/auth/iam/operator-sign-ins/{lookup,confirm,deny}`) need an active
  Owner (`owner-required`) with the browser's CSRF token. Confirm consumes a
  fresh step-up for this sign-in (`step-up-required` without one,
  `step-up-other-action` for another choice); deny needs none.
- **Codes.** An unknown code answers 404 `signin-code-unknown`, an expired one
  410 `signin-code-expired`, a used one 409 `signin-code-used`, a denied one
  409 `signin-code-denied`. Five unknown codes entered by one Owner within 15
  minutes lock code entry for that Owner for 15 minutes: the sixth entry, even
  with the right code, answers 429 `signin-locked`.
- **Session and device record.** Confirming creates the `oas.*` session of the
  chosen agent at once, with the device label, the key thumbprint (RFC 7638),
  the terminal's address at confirmation, the Owner's browser address and the
  confirming browser session id, and the kept classes. Its bearer is minted
  when the terminal next polls, so until then the session shows as **Waiting
  for terminal** and has no usable token. A confirmed sign-in that is not
  collected within the 10 minutes expires and its session ends. ES-4 enforces the
  thumbprint through a fresh DPoP proof on every request. Only the Settings
  path still creates unbound bearer sessions. The classes are recorded
  only; ES-7 admits their operations, so the session has the operator-agent
  role's authority and nothing more.
- **Devices.** Each operator agent lists its known devices (label, thumbprint,
  last confirmation and its address, last use of any of its sessions, live
  sessions). **Forget device** (`DELETE
  /api/auth/iam/operator-agents/{id}/devices/{deviceId}`, no step-up) ends every
  live session of that key for the agent at once, and a later sign-in with it
  shows as an unknown device.
- **Ending.** Revoking the confirming browser session from a session list
  (one session, or "sign out other sessions"), a password reset of the
  confirming person by an Owner, a password change by that person, and
  disabling that person end every live session it or they confirmed, and
  cancel those sessions' open approvals. A sign-out and the browser session's
  ordinary expiry do not. A session started in Settings is not affected by
  these rules.
- **Audit.** The IAM audit records `operator-signin.start` (label, thumbprint,
  requested agent and classes, address), `operator-signin.confirm` (agent,
  session, known device, classes, both addresses and whether they match),
  `operator-signin.deny`, `operator-signin.expire`, `operator-signin.issue`,
  `operator-device.forget`, and `operator-session.revoke` with the reason for
  each session an ending rule ended.

### Operator access by token, role, and confirmation level (Owner decision 06.12.2026)

The Owner decided on 06.12.2026 (card AGT-4747) how operators get into
Studio: "Ich möchte studio-op über einen Token einfach Access geben. Mit Rollen
und Rechten. Über zweiten Faktor bestätigen soll nur noch bei großen Dingen
passieren und selten. Und hätte ich gerne auch Schalter, um das zu bestimmen."
This supersedes, for operator API tokens and operator agent sessions, the
parts of the security model that gated routine work: SM-4 standing grants as
the gate for T1, SM-5 per-request approvals for operations the Owner sets to
`free` or `click`, and ES-3 terminal login as the only path to an operator
principal. The SM-4 and SM-5 sections below stay valid for team member
principals, for the optional terminal session, and for every operation at
`second-factor`.

- **A token is enough.** An API token with role `operator` (it binds the
  Operator agent role, optionally scoped to projects) runs every catalogued
  operation its role allows. It needs no operator agent, no terminal login,
  no standing grant, and no elevated class. `studio-op login` stays as an
  optional, device-bound alternative with the same rules.
- **The role decides what is possible, the level what is asked.** The role
  checks, the route floors, and the hard refusals are unchanged: access
  administration (`/api/auth/*`) and the Task Server plane (`/api/v1/*`) stay
  Owner-only, and an operator session still never reaches secrets, access,
  grants, the catalogue, keys, or production promotion. The policy step in
  `AccessSecurityMiddleware` classifies every operator token and operator
  session request through `OperatorOperationCatalog`. An uncatalogued write
  stays refused to a session (`operation-not-catalogued`) and is left to a
  token's role.
- **Confirmation levels.** Each level-gated operation has exactly one level
  (`OperatorConfirmationLevels`), stored as installation data in the access
  state, not in code:
  - `free`: runs at once and is audited.
  - `click`: opens an approval request; the Owner approves it with a click in
    Settings → Access → Waiting requests, without a step-up.
  - `second-factor`: opens an approval request; the Owner approves it after a
    fresh step-up (SM-5 below).

  The operation list stays code. Team member and Steering operations are not
  level-gated; they keep their team member grants.
- **Defaults** (the Owner can change them):

  | Level | Operations |
  |---|---|
  | `free` | `observe`, `host.inspect`, `host.logs.collect`, `card.requeue`, `card.steer`, `card.attention`, `card.archive`, `card.archive-override` (archive of a card with unintegrated delivery, AGT-5883), `card.accept` (a plain move into Completed or the Decision Desk accept, which the completion check admits only with green evidence), `attention.dismiss`, `operator-artifact.retry`, `operator-log.append`, `project.route-request.preview`, `project.route-request.apply` (a confirmed scoped route request), `card.route` (route or model of a card that is not running, AGT-4746), `card.prompt-append` (prompt append, AGT-4746), `card.exclusive` (mark a card to run alone in its project with a reason, or clear the mark, AGT-5029), `card.improvement` (name the loss a card should reduce and its target, or remove both, AGT-5509), `project.step-route.set` (review step models and their undo, AGT-4746), `routing.provider-preference` (provider preference for new and waiting cards, AGT-4746), `gate.rerun`, `host.drain`, `host.resume`, `service.restart`, `stage.deploy` (only with full gate evidence, SM-D2), `deploy.record` |
  | `click` | `card.accept-override`, `production.promote`, `host.configuration.apply`, `host.certificate.issue`, `host.certificate.revoke`, `project.testing.set`, `runner-capacity-trial`, `post-merge.stop-lift` |
  | `second-factor` | `secrets.change`, `keys.rotate`, `access.change`, `exposure.change`, `data.delete`, `history.rewrite`, `gate.bypass`, `host.enrollment`, `grant.change`, `catalogue.change` (changing a level), `deploy.blocker-override` |

  Deleting a card (`DELETE /api/tasks/{id}`) is `data.delete` and keeps the
  second factor, because it cannot be undone; archiving is a card's routine
  end. The Owner's list did not name host configuration, host certificates, the
  testing strategy, the capacity trial, the develop-stop lift, or the deploy
  blocker override. Routine host credentials and configuration wait for a
  click; the blocker override, which can drop pending pushes, keeps the
  second factor. Ending the kill switch is re-enabling an operator agent or
  issuing a new token, which is access administration and stays with the
  Owner's second factor.
- **Fixed levels and floors.** `observe` is always `free`. `access.change`,
  `grant.change`, and `catalogue.change` are always `second-factor`, so
  changing a level is itself `second-factor`. Some handlers act only on an
  Owner's decision of the exact request, so their level is at least `click`:
  `card.accept-override` (the override permission comes only with the
  approval, ES-D8 A), `gate.bypass`,
  `deploy.blocker-override`, and `post-merge.stop-lift`. A request below the
  floor answers 409 `confirmation-level-below-floor`, a fixed one 409
  `confirmation-level-fixed`.
- **What waits, and how it is decided.** A request at `click` or
  `second-factor` answers 403 `approval-required` with `approvalId`,
  `operation`, `tier`, `level`, `levelSwitch` (`Settings > Access >
  Confirmation levels`), and `link`, the absolute Studio URL
  `.../#/workspace/settings/access?approval=<id>`. The message names the
  level and the switch. The approval binds the principal, the token id (for a
  token) or the session id (for a session), the operation, and the parameter
  digest. The Owner decides it at the stricter of the level it was opened at
  and the operation's current level, so raising a level also raises the
  requests already waiting. An armed elevated class (ES) of a session still
  admits its operations until the class ends.
- **Override batches.** An operator token submits override batches
  (`POST /api/auth/operator-session/batches`, ES-8) like a session, and
  neither needs an elevated class. A batch records the level of its class's
  operation; the Owner confirms a `click` batch with a click and a
  `second-factor` batch with a step-up. An elevated class a session armed
  still limits its hourly items.
- **API.** Bodies are camelCase JSON.

  | Method and route | Permission | Body and answer |
  |---|---|---|
  | `GET /api/auth/iam/operator-confirmation-levels` | `access.read` | Answers every level-gated operation: `operation`, `title`, `tier`, `level`, `defaultLevel`, `changeable`, `floor`, `refusedToOperatorSessions` (a hard refusal), `changedAt`, `changedBy`. |
  | `PUT /api/auth/iam/operator-confirmation-levels/{operation}` | `access.manage`, active Owner's Studio session, fresh step-up | Takes `level` (`free`, `click`, or `second-factor`) and an optional `note` (at most 500 characters). Answers the operation's entry. Refusals: 400 `invalid-confirmation-level` or `invalid-note`, 403 `human-session-required`, `owner-required`, `step-up-required`, or `step-up-other-action`, 404 `operation-not-catalogued`, 409 `confirmation-level-fixed` or `confirmation-level-below-floor`. |
  | `PUT /api/auth/iam/operator-confirmation-levels` | `access.manage`, active Owner's Studio session, fresh step-up | One save of the levels page (AGT-4748): takes `changes` (1 or more `{ operation, level }`, each operation at most once) and an optional `note` for all of them. Every change is checked before the step-up is spent; one refused change refuses the whole save and leaves the step-up unspent. On success one step-up is spent and each change gets its own audit entry. Answers the changed entries in request order. Refusals: as the single change, except an unknown operation is 400 `operation-not-catalogued`; also 400 `invalid-confirmation-level-changes` (no changes or too many) and `duplicate-confirmation-level-change`. |
  | `GET /api/operator/access` | `workspace.read` | The calling principal: `actor`, `kind` (`api-token`, `operator-session`, `user`, or `local`), `delegatedBy`, `roles` (`role`, `scope`, `project`), `levels` (as above), and `switch`. |
  | `GET /api/operator/approvals/{id}` | `workspace.read`, the requesting token or session | The caller's own approval request: `id`, `operation`, `level`, `state`, `link`, `requestedAt`, `expiresAt`, `decidedBy`, `decidedAt`, `decisionNote`, `approvalExpiresAt`. Another principal's id answers 404 `approval-not-found`. |

  The `/api/auth/iam` routes are refused to every bearer principal
  (`token-route-denied`). A level change writes the IAM audit entry
  `operator-confirmation-level.change` with the level before and after and
  the note. The Owner changes levels in **Settings > Access > Confirmation
  levels** (AGT-4748): every level-gated operation in its group (cards,
  deploy and hosts, gates, models and routing, access, secrets and data) with
  a plain label, one line, its default, its last change, and a three-way
  switch. A fixed operation or a level below the floor stays visible and says
  why it cannot be chosen. Changed rows stay a draft until the Owner saves;
  a save asks for one second factor in place and sends one bulk `PUT`. The
  link `#/workspace/settings/access?section=confirmation-levels` opens the
  page at that section.
- **Traceability.** Every operator token request runs in the token's actor
  scope: its audit line and every timeline event and control plane entry it
  writes name `service-account:<id>` as actor and the Owner who created the
  token as `delegatedBy`. A session keeps
  `operator-agent:<id>/session:<sid>`. The audit line of a catalogued request
  names the operation, its tier, its `level`, and the approval and approving
  Owner when one admitted it. An approval request shows who asked, the exact
  request, and the stated reason.
- **Kill switch.** Ending all operator access also disables every API token
  account bound to the Operator agent role and revokes its token in the same
  save, and cancels its open approvals; the kill record lists them in
  `apiTokenIds`. While an out-of-band kill waits to be applied, no operator
  token is admitted. Viewer tokens are not operator tokens and keep working.
- **Migration.** Existing operator tokens already bind the Operator agent
  role (AGT-3186, OP-1) and need no change. Existing standing grants, the
  terminal session path, and elevated classes keep working until they are
  removed: grants can still be issued, renewed, and revoked, and team member
  principals still need them, but an operator token or session at level
  `free` needs none. Approval records written before the levels are decided
  with a second factor. Note the change in the deploy record of the release
  that ships it.

### Operator operation catalogue, tiers, and standing grants (SM-4)

> Revised by the Owner decision of 06.12.2026 (AGT-4747, section above): for
> an operator token or operator session, the role and the confirmation level
> decide; a standing grant no longer gates T1, and T2 waits for the Owner only
> at `click` or `second-factor`. The tiers stay as the catalogue's risk
> weight. The rules below still apply to team member principals.

Every operator session request passes the policy step in
`AccessSecurityMiddleware` (security model SM-4, decisions SM-D2 option A,
SM-D3 option A, and SM-D7 option A). A request outside the catalogue is
refused before any role binding is read.

- The operation catalogue (`OperatorOperationCatalog`) gives each operation an
  id, exactly one tier, and a scope kind (workspace, project, environment, or
  host). Every read (GET, HEAD, OPTIONS, and the read-only reference-status
  POST) is `observe` (T0). A write is catalogued only by a narrow route rule;
  any other write is refused with `operation-not-catalogued`. The typed host
  operations of the Operations Server are catalogued too: `host.inspect` is T0
  and `service.restart` is T1.
- T1 routine: `card.requeue` (a move into Backlog, Preparation, orchestrator
  prep, or Ready, and the failed-pickup restore), `card.steer` (continue),
  `service.restart`, `host.drain` and `host.resume`, `gate.rerun` (integration
  retry and a pipeline step run), `stage.deploy`, and `production.promote`.
  A stage deploy or promotion is T1 only when the commit has full gate
  evidence: a green post-merge run on exactly that commit in which every
  command passed (D2). Without it the same request is `gate.bypass`.
- T2 high risk: `secrets.change`, `exposure.change`, `data.delete` (every
  catalogued delete), `history.rewrite`, `gate.bypass` (merge, external
  completion, or a move into Human review), `card.accept-override` (a move into Completed with
  `operatorOverride`), `card.archive-override` (a move into Archive with
  `archiveOverride`), `keys.rotate`, `host.enrollment`, `access.change`,
  `grant.change`, and `catalogue.change`. A plain move into Archive is the T1
  `card.archive` (AGT-4743), and a plain move into Completed the T1
  `card.accept` (AGT-4747).
  A T2 request runs only under the Owner's approval of exactly that request
  (SM-5, next section); without one it is refused with `approval-required`.
  A T2 request on access administration or the Task Server plane
  (`/api/auth/*`, `/api/v1/*`) is refused there and never becomes an approval
  request, because no operator session may call those routes. The operation
  list is code; the confirmation level of each operation is installation data
  the Owner changes with a second factor (AGT-4747).
- The operator agent has no operation that pushes a protected branch (D3). A
  change reaches `develop` or `main` as a card through the gate.
- A T1 request is admitted only under a live standing grant of the operator
  agent that names the operation, covers the request's scope (a workspace
  grant covers everything, a project grant its project and environments, an
  environment grant one project environment, a host grant one host), is inside
  its optional daily UTC window, and has hourly rate left. Otherwise it is
  refused with `grant-required`, `grant-outside-window`, or
  `grant-rate-exceeded`. A refusal answers 403 with `error`, `operation`, and
  `tier`. The role bindings still apply after the policy step.
- A standing grant (`/api/auth/iam/standing-grants`) records the principal,
  tier T1, operation set, scope, rate per hour, optional window, issuer, issue
  time, expiry (default 7 days, at most 30), renewal, revocation, and reason.
  Only an active Owner issues, renews, or revokes one in Settings → Access →
  Standing grants. Issuing and renewing consume a fresh step-up (five minutes,
  single use); revoking needs none. Disabling the operator agent revokes its
  grants. The policy step reads the grant records under the store lock on
  every request, so a grant stops admitting at its expiry and on the first
  request after its revocation, well inside 60 seconds. The rate counts
  admitted requests of the last hour and is persisted with the grant, so a
  restart does not reset it.
- The catalogue and grant routes sit under `/api/auth/iam`, so an API token,
  a service account token, or an operator session gets 403 on all of them.
  Request and response bodies are camelCase JSON; tiers are `"T0"`, `"T1"`,
  and `"T2"`.

  | Method and route | Permission | Body and answer |
  |---|---|---|
  | `GET /api/auth/iam/operator-catalogue` | `access.read` | Answers `operations` (`id`, `tier`, `scopeKind`, `title`), `defaultGrantDays` (7), `maxGrantDays` (30), `defaultRatePerHour` (10), and `maxRatePerHour` (120). |
  | `GET /api/auth/iam/standing-grants?principalId=<opa id>` | `access.read` | Answers every grant, newest first; `principalId` is optional and narrows the list to one operator agent. |
  | `POST /api/auth/iam/standing-grants` | `access.manage`, active Owner, fresh step-up | Takes `principalId`, `operations` (catalogued T1 ids), `scope` (`kind` of `workspace`, `project`, `environment`, or `host`, with `project`, `environment` (`stage` or `production`), or `host` as the kind needs), `ratePerHour` (1 to 120, default 10), optional `window` (`startUtc`, `endUtc` as `HH:mm`), `expiresInDays` (1 to 30, default 7), and `reason` (at most 500 characters). Answers the grant. |
  | `POST /api/auth/iam/standing-grants/{id}/renew` | `access.manage`, active Owner, fresh step-up | Takes optional `expiresInDays` and sets the expiry that many days from now. A revoked or expired grant answers 409 `standing-grant-ended`. |
  | `POST /api/auth/iam/standing-grants/{id}/revoke` | `access.manage`, active Owner | Takes optional `reason`. Revoking a revoked grant answers it unchanged. |

  A grant answer carries `id` (`sgr_*`), `principalId`, `principalName`,
  `tier`, `operations`, `scope`, `ratePerHour`, `window`, `issuedBy`,
  `issuedAt`, `expiresAt`, `renewedAt`, `renewedBy`, `revokedAt`,
  `revokedBy`, `reason`, `revokeReason`, `state` (`active`, `expired`, or
  `revoked`), and `usesLastHour`. The step-up comes from
  `POST /api/auth/step-up` within the five minutes before the change, names
  exactly this change, and is used up by it. Refusals answer `error` and a message: 400
  `grant-operation-required`, `grant-operation-invalid` (not catalogued or not
  T1), `invalid-scope`, `grant-scope-mismatch` (for example a host operation
  in a project scope), `invalid-rate`, `invalid-window`, `invalid-lifetime`,
  `reason-required`, or `invalid-reason`; 403 `owner-required`,
  `step-up-required`, or `step-up-other-action`; 404 `operator-agent-not-found` (unknown or disabled
  agent) or `standing-grant-not-found`.
- Grant changes are written to the IAM audit (`standing-grant.create`,
  `.renew`, `.revoke`). Each operator request's audit entry names the
  operation, its tier, the admitting grant id, or the policy refusal.
  `OperatorOperationCatalogInventoryTests` fails for a route matched by two
  rules, a rule that matches no mapped route, or a typed operation without a
  catalogue entry.

### Team member principals and team stop (PT-2)

Team member principals (PT-2, PT-D10 option B) use the same identity store and
operator policy step. Each activated team member has an `opa_teamMember_*` service
account of origin `teamMember`, linked to its role descriptor and workspace.
Activation issues one T1 standing grant for its descriptor operations and
project scope for the team duration of the workspace (seven days by default);
deactivation revokes the grant and every occurrence session.
The platform mints an `oas.*` session for one occurrence id, valid for at most
30 minutes. Calls must carry the matching `X-TeamMember-Occurrence-Id`; the actor
is `team member:<id>/session:<sid>` and `delegatedBy` names the activating Owner.
The catalogue has four T1 publication operations and four T1 manager
operations. The latter can only enter a manager descriptor's activation
grant. Card, repository file and log instruction sources are admitted only
for publication; manager actions reject them. PT-4 and PT-10 own the
publication and manager handlers, which currently answer 501 after admission.

`POST /api/workspaces/{id}/team-members/stop-all` is an Owner action without
step-up. It disables every team member principal in that workspace, revokes all
their sessions and grants in one access-state save, marks activations inactive
while keeping their history, and writes a
`team-member.stop-all` IAM audit entry. `POST .../renew-grants` takes one fresh
Owner step-up and renews the live grants of every active team member for the
team duration; an expired grant is replaced and a paused grant continues. The
answer has `grants` and `skipped`. A
member without an enabled access identity does not stop the others: `skipped`
lists it as `{ instanceId, displayName, roleTitle, reason }` with the reason
`team-member-principal-not-found`, and the list is empty when every member has
one. Renewal neither creates nor enables an identity; deactivate and activate
the member to get one. When no member has an identity, the route answers `404
team-member-principal-not-found` and the step-up stays unused. An account from
before the member ids gets its `TeamMemberInstanceId` when the Studio loads the
team member records; an account that already has an id keeps it.

When members stand still because their permission ended or ends within 24
hours, or because their last three started sessions failed, Needs you shows one
`team-standstill` item for the workspace, and the Team page shows the same
sentences (AGT-5391). The item renews nothing by itself: its button calls
`POST .../renew-grants` with the Owner step-up described above. A person
without the right sees "Only the owner can renew the permission." and the route
refuses the call; operator and runner tokens cannot renew. Installation-wide
readers and people with `workspace.read` in a project of the workspace see the
item. See [Team stands still](../../system/domains/tasks.md#team-stands-still-agt-5391).

`GET .../team-members/brief` and its details
`/brief/goals/{projectId}/{key}`, `/brief/archive` and
`/brief/members/{instanceId}` declare
`workspace.read` as the other team member reads do; they return only goals,
card titles and documents of projects the person may read, no grant ids, and
whether the person is the Owner who may renew.

The SM-2 End all operator access action also disables team member principals
and revokes their sessions and grants.

The Owner sets the team duration with one fresh step-up for exactly that choice:
`PUT .../grant-duration` takes `7-days`, `30-days`, `90-days` or `until-ended`,
and renews every active team member in the same save (AGT-5466). Its answer has
the same `grants` and `skipped`, and it saves the choice even when no member has
an access identity. The 30-day
maximum of operator agent grants does not change. A grant with `until-ended`
has the state `paused` once its member completed no run for 30 days. The
deadline is in the grant's `expiresAt`, so admission stops there even while no
sweep runs. The IAM audit records the choice as
`team-member.grants.set-duration` (actor, `duration`, `previous`, `grantIds`),
a pause as `standing-grant.pause` (actor `system`, `lastRunAt`) and the
continuation as `standing-grant.continue`. Stop all, deactivation and the kill
switch end such a grant at once. See
[Duration of team rights](../../system/contracts/team-definition.md#duration-of-team-rights).

### Operator kill switch (security model SM-2)

The Owner ends operator access in one step
([security model Dossier](../../security-model/index.html), decision D1
option O4 with O3 as the transition path, and decision D7 option A, both as
recommended). The kill acts on the operator's Studio identity and on its typed
Operations Server principals; host certificates (O3) join it with SM-6. A
session lasts at most 8 hours, and every refusal lands within 60 seconds. The
switch only removes authority, so it asks for no step-up; resuming means
creating a new operator agent and starting a session, which only the Owner can
do.

- **End all operator access** in Settings → Access → Kill switch
  (`POST /api/auth/iam/operator-kill-switch/end-all`, Owner only) disables
  every operator agent and revokes every session and every operator API token
  (an API token bound to the Operator agent role, AGT-4747; listed in
  `apiTokenIds`) in one save of the access state. The next request of any session is refused (`401`), and no new
  session can be started for a disabled principal. The same step then revokes
  the operator's Operations Server principals and cancels their queued
  operations (running ones are asked to stop). The same save revokes every
  live standing grant (SM-4) of those agents (`RevokedBy` is the Owner, or
  `system:control-plane-host` for the out-of-band command, reason `operator
  kill switch`), each with a `standing-grant.revoke` IAM audit entry, and the
  kill record lists them in `standingGrantIds`. No future grant can be issued
  or renewed, because a grant needs an enabled operator agent. A per-session
  kill keeps the agent's grants. The same save also cancels every open
  (pending or approved) approval request (SM-5) of those agents (reason
  `operator kill switch`), each with an `operator-approval.cancel` IAM audit
  entry, and the kill record lists them in `approvalIds`; a cancelled approval
  never runs (`approval-cancelled`). Host certificates (SM-6) join this step
  when that slice exists.
- **End session** on one session row
  (`POST /api/auth/iam/operator-agents/{id}/sessions/{sid}/kill`) refuses that
  session at once while the agent and its other sessions keep working. It
  cancels the open approval requests of that session only.
- Every use writes one entry in the control plane audit chain with stream
  `kill-switch` and its own event type: `operator-kill.all`,
  `operator-kill.session`, or `operator-kill.drill`. The Operations Server
  revocation that follows a kill writes `operator-kill.operations-server`
  (`ok`, or `failed` for its first failure). Each use also posts an
  `operator_kill_switch` event to the operator feed for the Owner; ending all
  access is an acute event, a passed drill a quiet one.
- **Operations Server.** A principal in the Operations Server principal file
  belongs to an operator agent when it names it in `operatorAgentId`. Studio
  calls `POST /api/operations/v1/principals/revoke-operators` with its own
  control plane principal, which needs the scope `principals.revoke`; an
  operator principal can never call it. The Operations Server adds the
  principals and their operator agent ids to its revocation list
  (`Operations:RevocationsFile`, default `operator-revocations.json` in its
  data directory), replaced atomically and read on every request like the
  principal file, which stays read-only. A principal added later for a revoked
  operator agent is refused too. A failed call stays pending and is retried with backoff from 2 to
  30 seconds until it succeeds; the Settings view shows it as pending.

  | Setting | Meaning |
  | --- | --- |
  | `Security:OperatorKillSwitch:OperationsServer:Url` | Base URL of the Operations Server; HTTPS only, no redirects. |
  | `Security:OperatorKillSwitch:OperationsServer:CredentialFile` | File with the control plane principal's bearer; read per call. |
  | `Security:OperatorKillSwitch:DrillIntervalHours` | Scheduled drill interval (default 720, one drill per 30 days; `0` turns it off). |
  | `Security:OperatorKillSwitch:PollSeconds` | How often the API checks the out-of-band latch and retries (default 2). |

- **Out of band.** When the UI is unreachable, the command on the control
  plane host `dotnet OrchestratorApi.dll --end-operator-access [--reason TEXT]`
  first writes the latch `.security/operator-kill-switch.request.json`; while
  it exists every operator session is refused. With the API stopped (the
  command takes the API's exclusive `.security/control-plane.lock`) the
  command applies the kill itself through the same coordinator, so the audit
  gets the same `operator-kill.all` entry with trigger `out-of-band` and actor
  `system:control-plane-host`; the Owner notice and any pending Operations
  Server revocation follow when the API starts, and the API re-enforces the
  kill on the state it loaded before removing the latch. With the API running
  the API applies the latch within one poll interval and the command waits for
  that. When the Operations Server is not reachable, `operations-server
  revoke-operators <principals-file> <data-directory> [operator agent ids]` on
  its host does the same revocation and cancellation locally.
- **Drill.** A drill creates a test principal with one session (hidden from
  the operator list), checks that the session is admitted, runs the same kill
  for that principal alone, and measures the time until Studio refuses the
  session and the Operations Server revocation returns. It passes when both
  happen within 60 seconds and every real operator session is still live. The
  scheduled drill runs one interval after the schedule starts and then every
  interval; **Run drill now** runs one on request. Each result (duration,
  Studio and Operations Server times, pass or the named failure) is kept in
  `.security/operator-kill-switch.json` and in the `operator-kill.drill` audit
  entry; a failed drill is an acute operator feed event. A drill does not run
  while an out-of-band latch is pending (`operator-kill-pending`), and a drill
  that stops before its kill step still disables its test principal, so no
  drill session outlives a kill.

The minimum Runner scopes are `runner.claim`, `runner.lease`, `runner.logs`,
`runner.events`, `runner.artifacts`, and `runner.completion`. Reading the prompt
and the attachments of a claimed task is covered by `runner.claim` and needs
the task's live lease. Lease requests bind the wire `runnerId` to the
authenticated service identity. A Runner credential on a route this server
does not map, such as a standalone Task Server feature route called against
the monolith, gets `404` with code `route-not-mapped`; the host then pauses
that poll loop for an hour and logs it once. The device sign-in and Git setup
claim loops instead stop for the life of the host process. Anonymous callers
still get `401`.
`HostRouteClassificationTests` classifies every route the host client calls.

The monolith maps the device sign-in (`/api/v1/management/device-logins`,
`/api/v1/runners/{id}/device-login/*`) and Git setup
(`/api/v1/management/runner-git-setups`, `/api/v1/runners/{id}/git-setups/*`)
routes itself (AGT-3432). The management routes are Owner-only. A host claims
with its own credential: `runner.claim` for the claims and the device sign-in
reports, `runner.events` for the Git setup reports. An empty queue answers
`204`. While a claim poll fails, the host backs off from 2 seconds up to
1 minute. It logs the status and refusal code once for each distinct failure,
logs the repeat count when the failure changes or the poll recovers, and goes
back to 2 seconds after an answer.

### Owner approval with step-up (SM-5)

> Revised by the Owner decision of 06.12.2026 (AGT-4747): an operator token or
> operator session opens an approval request only for an operation at `click`
> or `second-factor`. The Owner decides a `click` request without a step-up and
> a `second-factor` request with one. A token's request binds its token id
> where a session's binds the session id.

A T2 operator request becomes an approval request instead of an effect
(security model SM-5, decision SM-D8 option A: the Owner decides in Studio
with step-up; an optional push notification only links there).

- **When it opens.** The policy step defers a T2 request until the route
  floors and the session's role bindings admit it, so the Owner is asked only
  about requests that could run. Without an `X-Operator-Approval` header the
  store opens an approval request and the answer is 403
  `approval-required` with `approvalId`, `operation`, and `tier`. A retry of
  the same request from the same session while the request is pending
  answers the same `approvalId`. One session holds at most 20 open (pending
  or approved) requests; the next answers 429 `approval-queue-full`. A body
  too large to digest in full (over 16 MB) answers 403 `approval-unbindable`.
- **What the Owner reads first (AGT-5467).** `explanation` says in plain
  words what the request does: `sentence` ("Delete card AGT-12"), `effect`,
  `undo` ("Can be undone: yes, by moving the card back."), and
  `contentNotice`. Studio writes them from the texts of the operation in
  `OperatorApprovalTexts` and fills in names only from the bound method,
  path, query, body, and target, never from the agent's reason or another
  free text. A value that is no clear name (markup, a second sentence, a
  field named twice) is left out, and a cut body lends no value at all.
  For some operations the text depends on a body value, such as `exclusive`
  or `dryRun`. When Studio cannot read that value (no stored body, a body that
  is cut, not shown, or not JSON, a field named twice, a hidden value), it
  never shows the text of another case (AGT-5508): `sentence` is "The server
  cannot read from this request what it will do.", `effect` "Read the full
  request at the agent before you decide.", and `undo` "Can be undone: not
  known." A readable body without the field keeps the text of the default case.
  `contentNotice` says when content is cut, hidden, or left out; the pages
  show it next to the approve button, and it is `null` when everything is
  shown. The agent's reason stands apart as its own words. The request
  itself is below **Show the request**. An operation that can wait for the
  Owner needs texts; `OperatorApprovalExplanationTests` fails without them.
- **What the request shows.** The operation and its tier, the request line
  (method, path, query), the parameters (the JSON body indented, with the
  values of secret-like fields such as `value`, `token`, `password`, `key`,
  or `credential` masked, reference names such as `cardKey` or
  `idempotencyKey` readable, other bodies through the credential redactor), the
  parameter digest, the target (project and task), the session actor
  `operator-agent:<id>/session:<sid>`, the instruction source, and the
  agent's stated reason. The agent states the source in
  `X-Operator-Instruction-Source` (`owner-chat`, `card`, `repository-file`,
  `web-page`, or `log`; anything else is recorded as `unstated`) and the
  reason in `X-Operator-Reason` (percent-encoded UTF-8; a longer reason is
  cut to 500 characters, ends with an ellipsis, and sets `contentNotice`). Every source except `owner-chat` is shown as untrusted
  content that can propose but never authorize. The masked view is for
  review only; the digest binds the exact bytes.
- **Deciding.** Only an active Owner approves or rejects, in Settings →
  Access → Waiting requests, in the Decision Desk, or on the phone page. Each
  decision consumes a fresh step-up
  (`POST /api/auth/step-up` within the five minutes before, single use) for
  exactly this decision and its note; without one the decision is refused with
  403 `step-up-required`, with one for something else with 403
  `step-up-other-action`. A
  request at `click` needs no step-up (AGT-4747). Several selected requests
  are decided in one bulk decision that spends one step-up for all of them
  (AGT-4748). The
  deciding actor is the user of the authenticated Studio session. No header
  (`X-Client-Id` included) and no body field names it; a bearer principal
  (service account, API token, or operator session) is refused on these
  routes even if it sends the Owner's id. The Owner has 15 minutes from the
  request to decide; afterwards the request is `expired` and a decision
  answers 409 `approval-expired`. A decision is final (409
  `approval-decided`).
- **Running it.** The agent repeats the exact request with
  `X-Operator-Approval: <id>`. It runs only when the approval belongs to the
  same operator agent and session, names the same operation, matches the
  parameter digest (method, path, query, and body), is approved, unused, and
  within 15 minutes of the decision. The store marks it used under its lock
  before the handler runs, so a replay or a concurrent copy finds it used.
  The role bindings still apply. Refusals answer 403 with
  `approval-not-found` (unknown, or another session's), `approval-pending`,
  `approval-rejected`, `approval-used`, `approval-expired`,
  `approval-cancelled`, or `approval-digest-mismatch` (a changed card, query,
  or body); the approval check answers before the target is resolved, so a
  replay after the target was deleted still answers `approval-used`. The
  response status of the admitted request is recorded against the approval
  (`resultStatus`).
- **Cancelling.** Revoking the session or disabling the operator agent
  cancels its open approvals.
- **Audit.** The IAM stream records `operator-approval.request` (session
  actor), `.approve` and `.reject` (`human:<owner id>`), `.execute` (with the
  answer status), and `.cancel`. Every operator request entry that concerned
  an approval carries `approvalId` next to `policyReason` and the parameter
  digest.
- **Notification.** A new request emits one operator-feed event
  (`operator_approval_requested`) with a link to
  `#/workspace/settings/access?approval=<id>`. When
  `OperatorApprovals:Push:Url` is set (HTTPS, or HTTP on loopback), the
  notifier also posts `approvalId`, `title`, `message`, and `url` as JSON to
  that endpoint, with the bearer from `OperatorApprovals:Push:TokenFile` if
  set; `OperatorApprovals:StudioUrl` gives the link its address. The
  notification carries no token, digest, or decision route, so receiving it
  approves nothing. Delivery runs off the request path from a bounded queue;
  a failed delivery is logged and the request stays in Studio.

  | Method and route | Permission | Body and answer |
  |---|---|---|
  | `GET /api/auth/iam/operator-approvals?principalId=<opa id>` | `access.read` | Answers every approval, newest first: `id` (`apr_*`), `principalId`, `principalName`, `sessionId`, `actor`, `delegatedBy`, `operation`, `operationTitle`, `tier`, `method`, `path`, `query`, `parameters`, `parameterDigest`, `target`, `instructionSource`, `reason`, `requestedAt`, `expiresAt`, `state` (`pending`, `approved`, `rejected`, `used`, `expired`, or `cancelled`), `decidedBy`, `decidedAt`, `decisionNote`, `approvalExpiresAt`, `usedAt`, `resultStatus`, `cancelledAt`, `cancelReason`, and `explanation` (`sentence`, `effect`, `undo`, `contentNotice`). |
  | `POST /api/auth/iam/operator-approvals/{id}/approve` | `access.manage`, active Owner, fresh step-up | Takes optional `note` (at most 500 characters). Answers the approval. Refusals: 403 `owner-required`, `step-up-required`, `step-up-other-action`, or `human-session-required`; 404 `approval-not-found`; 409 `approval-expired`, `approval-decided`, `approval-cancelled`, or `approval-used`; 400 `invalid-note`. |
  | `POST /api/auth/iam/operator-approvals/{id}/reject` | `access.manage`, active Owner, fresh step-up | As approve. |
  | `POST /api/auth/iam/operator-approvals/decide` | `access.manage`, active Owner's Studio session; a fresh step-up when any named request is decided at `second-factor` | Decides several waiting requests at once (AGT-4748). Takes `approve` (`true` or `false`, required) and `items` (1 to 100 `{ id, note? }`, each id at most once). A request that is no longer waiting is answered with its refusal and does not block the others. If any request to decide needs a second factor, one step-up for exactly this list covers them all and is spent once; without it nothing is decided (403 `step-up-required`), and with one for another list neither (403 `step-up-other-action`). Each decision gets its own audit entry with `bulkSize`. Answers one outcome per item in request order: `id`, `approval` (the decided approval or `null`), `error`, and `message` (for example `approval-not-found`, `approval-decided`, `approval-expired`). Refusals: 400 `invalid-approval-decisions`, `duplicate-approval-decision`, or `invalid-note`; 403 `owner-required`, `step-up-required`, `step-up-other-action`, or `human-session-required`. |

  Settled approvals stay in the identity store for 30 days.
  `OperatorApprovalFlowTests` cover the end-to-end flow, the override
  acceptance and archive override of [ES-2](#card-overrides-as-a-permission-es-2), replay, a changed
  parameter, another session, expiry, a forged actor header, and the push
  link; `OperatorApprovalTests` cover the lifecycle matrix, step-up,
  cancellation, the queue limit, and masking.

### Card overrides as a permission (ES-2)

An override acceptance (`operatorOverride` on a move into Completed) and an
archive override (`archiveOverride` on a move into Archive) need the
permission `project.cards.override` in the card's project (Dossier
operator-elevated-session ES-2, decision ES-D8 option A). Both move routes,
`PUT /api/tasks/{id}/state` and `POST /api/tasks/{id}/move`, check it in place
of the former projected Admin or Owner role and the human-Owner check.

- **Who holds it.** Owner and Admin, by role. Developer, Operator agent,
  Product, Reviewer, Viewer, and Approver do not. A caller without it is
  refused with 403 `operator-authority-required` and
  `permission: project.cards.override`. In the local profile without a
  principal the local operator holds it, as it held the override completion
  before.
- **Operator sessions.** The catalogue resolves the two moves to
  `card.accept-override` and `card.archive-override` (T2, project scope). A
  request without approval opens an SM-5 approval request (403
  `approval-required`); after the Owner approves it with step-up, the exact
  replay carries `project.cards.override` for that one request and completes
  or archives the card. Since AGT-5883 an archive override opens that request
  only when the Owner raised `card.archive-override` or `card.archive` above
  `free`; at `free` it follows the [routine archive](#routine-archive-agt-4743).
  No other operation, principal, or break-glass window
  gains the permission. One approval covers one card (ES-D9: the single
  request path until batch confirmation, ES-8).
- **Reason.** The written reason stays mandatory (at least eight characters).
  An operator session's override without a usable reason is refused with the
  move routes' 400 reason error before it opens an approval request, so the
  Owner is never asked about a request that cannot run.
- **Attribution.** Every timeline event of an approved request carries the
  session as actor, `delegatedBy`, and `details.approvalId` and
  `details.approvedBy` (`human:<owner id>`). The integration override event
  and the `archive_override` event carry the reason; the archive override row
  in `<project>/.audit/archive-overrides.jsonl` names `approvalId` and
  `approvedBy`. The operator session's control plane audit entry for the move
  carries `operation`, `approvalId`, `approvedBy` (the Owner's user id), and
  `reason`.
- The lane write itself accepts an archive override only from a human actor,
  from the operator session of an approved request, or from the operator
  principal the level `free` admitted for this request. Any other automated
  actor is refused with 403 `archive-override-refused`, also through an
  internal caller.

| Caller | Override with a reason | Without a reason |
|---|---|---|
| Owner, Admin of the card's project | 200, the card moves | 400 reason error |
| Developer, Product, Reviewer, Viewer, Approver | 403 `operator-authority-required`, `permission: project.cards.override` | `operatorOverride`: 400 reason error; `archiveOverride`: 403 as with a reason |
| Operator session, no approval | 403 `approval-required` (opens an SM-5 request); an archive override at level `free`: 200 | 400 reason error, no approval request |
| Operator session, replay under the Owner's approval | 200 once; a second replay 403 `approval-used` | not reachable: no approval opens |

The move routes keep their order of checks: `operatorOverride` checks the
target lane, then the reason, then the permission, and `archiveOverride`
checks the target lane, then the permission, then the reason. `archiveOverride` on a move to any lane
but Archive stays 400.

`OperatorApprovalFlowTests` cover both operator paths, the missing reason, the
uncatalogued plain archive, and the workspace-bound requeue;
`IamHandlerAccessTests` cover the Developer refusal and the direct Admin and
Owner overrides; `PermissionEvaluatorTests` and
`OperatorOperationCatalogInventoryTests` cover the holders and the card move
refinement.

### Break-glass windows (SM-7)

Decision SM-D9 option A uses a sealed offline credential and a fresh second
factor. In Settings > Access > Break-glass windows, the Owner issues a random
credential after step-up, stores the one-time value offline, then opens a
window by presenting it with another fresh step-up. Opening consumes that
credential. The Owner names one to twenty live operator session IDs, a review
project ID or short code, and a duration of one or two hours. The window is
refused until an off-host append-only sink is configured. It is
bounded to those sessions and expires at its recorded end even when the API
has not yet run its close sweep. Revoking a session or using the kill switch
still ends that session immediately. The window skips the T1 grant and T2
approval gates for its named sessions while retaining the operation catalogue,
the session's role bindings, and the hard denial of access administration,
audit writes, and Task Server routes.
Host certificates issued under a window expire no later than that window;
new issuance stops when it ends.

The control plane records `break-glass.open`, each named session's requests,
and `break-glass.close` in the distinct `break-glass` audit stream. It also
appends the exact hashed lines to `.security/break-glass-journal.jsonl` with
owner-only permissions; the SM-1 forwarder sends them to the configured
write-once sink. Opening raises an acute operator-feed alert. When the API
is stopped, `--open-break-glass` accepts the offline credential and a current
TOTP code from hidden terminal input, writes the opening event to the host
journal and forwards it to the configured sink. A configured sink is required
for that host command. `--record-break-glass` requires another current TOTP
code to record an offline host action in both places while the window is live.
After recovery, the sweep alerts on any offline opening,
closes elapsed windows, and creates one deterministic review card in the named
project's Human review lane. The card lists the window's audit entries and
asks the reviewer to reconcile the chain with the host journal and sink. A
retry finds the same card after a crash between card creation and saving its
ID.

`GET /api/auth/iam/break-glass/windows` lists windows. `POST .../credential`
issues the one-time credential after step-up. `POST .../windows` opens a window
with `credential`, `sessionIds`, `project`, and `lifetimeHours`, after another
step-up. `POST .../windows/{id}/close` closes early and reconciles its review
card. All routes require an active Owner; bearer principals cannot use them.
The host command and custody steps are in the
[operator setup guide](../setup/operator-agent.md#break-glass-custody-and-host-recovery).

### Host operations and certificates (security model SM-6)

SM-D1 uses option O4 for routine work and option O3 for a bounded transition.
The supported networked Compose stack starts the Operations Server and an
outbound local Operations Agent on the private website network. The Operations
Server has separate service and agent principals, no browser credentials, and
a loopback-only host port for private tunnels to other enrolled hosts. An
existing installation needs the Operations image digests, a Studio host CA
outside the data directory, and a certificate receipt directory before the
new Compose stack starts; follow the
[website update procedure](../setup/studio-website.md#first-update-that-adds-operations-server).
The public Docker firewall covers their addresses in the full website subnet;
the website systemd unit verifies that the subnet rule is first in
`DOCKER-USER` before Compose starts the public edge. Studio's
service credential is readable only by the API's dedicated Operations group
inside its mounted secret volume; the agent credential has a separate volume.
Studio's `POST /api/hosts/{id}/{inspect|restart|drain|resume|logs|configuration}`
routes accept an operator session only after the SM-4 policy step. The route
selects a typed catalogue entry and a host standing grant where T1 applies;
the handler submits the command with the session actor to the Operations
Server. The local agent advertises only operations whose host-owned allowlist
is present. Requests supply names and digests, never executable paths or
shell text.

The operations are `host.inspect` (T0), `service.restart` (T1), `host.drain`
and `host.resume` (T1), `host.logs.collect` (T0), and
`host.configuration.apply` (T1). Drain and resume call the fixed
`agent-host host-agent` role commands with a configured host-agent file. Log
collection reads the last 8192 bytes of an allowlisted file. Configuration
apply copies at most 1 MiB from a host-owned reviewed source after its SHA-256
matches both the allowlist and the command, then atomically replaces one
allowlisted target. Studio appends a hash-chained control plane audit entry
before submitting each operator host command, including the actor, host,
operation, input digest and idempotency key. The server validates each input
and output shape. It
stores every attempt transition in a SQLite table with update and delete
triggers that refuse mutation. Before executing, the agent appends an
owner-only host journal line and sends it to the server. The server accepts
the receipt only when the dispatched central history matches the actor,
agent, operation, and digest; a mismatch emits
`host-journal-without-central-audit`. The result follows the existing durable
spool and replay path.

For a command outside this catalogue, an operator session with a covering
host grant may request an operations user certificate at
`POST /api/hosts/{id}/certificates`. Studio's CA private key is mounted from a
host secret outside the API data directory. Operations certificates have the
sole principal `agent-operations`, a fixed forced command, no extensions, and a validity
interval ending 59 minutes after issue. The forced command accepts only the
exact commands listed in `deploy/agent-host/agent-operations-command`.
`POST /api/hosts/{id}/certificates/{certificateId}/revoke` builds an OpenSSH
KRL and publishes it to the Operations Server; agents that have a
`revokedKeysFile` configured download and atomically install the newest KRL
on each poll. Hosts configure `RevokedKeys` and `TrustedUserCAKeys`, disable
password and standing authorized-key login for this account, and keep the
operations account unprivileged. The [operator setup guide](../setup/operator-agent.md)
has the migration sequence.

### Operator guardrails on card rounds (AGT-3483)

Two guardrails of the
[operator-agent-level Dossier](../../operator-agent-level/index.html) are
enforced by the server, for human sessions, API tokens and operator-agent
sessions alike. No route was added; the existing routes changed as follows.

- `POST /api/tasks/{id}/continue` starts a queued round from the card's latest
  recorded result ref and returns it as `base`. The optional `baseRef` must be
  one of the card's own result refs: any other value is refused with
  `400 base-ref-not-on-card` before the card is written, so a caller cannot
  point a run at an arbitrary branch of the repository.
- Continue (every mode), preview feedback, the orchestrator-log steer override
  and an operator requeue (`move`, `state`, `batch-move` into a run lane) of a
  member of a batch under isolation answer `409 batch-isolation-active` with
  the flight id. Batch gate eject stays allowed. The refusal is the same for
  every principal: it protects the delivery under test, not an access level.

The operator-facing description is in the
[operator API reference](../../system/contracts/operator-api.md).

### Runner credential binding (SM-9)

Every runner credential is bound to its host, its role, and an explicit
project set (security-model Dossier SM-9, decision D7 option A). Scopes still
decide the route family; the binding decides which work inside it.

- **Projects.** In the monolith, the enrollment code names the projects
  (`POST /api/auth/runner-enrollments` with `projects`; `*` grants all, an
  empty list grants none). The Owner changes them with
  `PUT /api/auth/runners/{id}/projects` or in Settings > Access. A Ready card
  whose project none of its live runners may work in names them and links the
  Owner to that page. On the Task
  Server the projects are the host's project policy
  (`PUT /api/v1/hosts/{hostId}/project-policy`). With authentication on, a host
  without a policy holds no project; an empty claim names
  `host-project-policy-missing`.
- **Host.** A Task Server runner credential is pinned to the host id of its
  first registration, or to the host its enrolment names. A registration from
  another host id is refused with `runner-host-mismatch` (a copied credential).
  A monolith runner identity is one enrolled host. The deprecated shared
  `RunnerBearerToken` names no runner and is therefore bound to nothing.
- **Role.** A Task Server enrolment code records `coding` or `review`
  (host join tokens set it from the host role). A coding credential cannot
  claim reviews and a review credential cannot claim coding work
  (`runner-role-mismatch`). Without a recorded role, a credential that can
  claim only one kind of work has that role. In the monolith the exclusive
  scopes (`orchestration.write`, `runner.deploy`, `runner.release`,
  `gate.execute`) remain the role.
- **Card reads.** A runner reads a card only while it holds that card's live
  coding lease or review attempt (`runner-card-not-leased`). On the Task Server
  a runner that ran an earlier attempt of a finished card may read its
  lifecycle (key, lane, archive state, timestamps) with title and body withheld,
  which salvage retention needs. The monolith refuses that read; salvage then
  keeps the entry.
- **Claims and reports.** Coding, review, review package and publication claims select only
  work of bound projects. Run, review-attempt, review-package-attempt and gate routes act only on the
  caller's own claim (`runner-not-claimant`), reads included; a reviewer may
  read the source run of the attempt it holds.
- **Other reads.** On the Task Server every route a runner credential reaches
  only through `tasks:read` is refused (`runner-route-denied`) unless
  `RunnerRoutePolicy` lists it: installation metadata such as
  `/api/v1/artifact-limits`, its own host's capacity, the bound projects and
  their repositories and source facts, and the claimed card, run, review or
  gate. Studio, board, workspace and management reads are not runner reads.
- **Repository tokens.** `POST /api/v1/runners/{runnerId}/repository-credentials`
  mints GitHub App tokens only for the repositories of bound projects; a
  credential without projects receives none. In the networked monolith,
  **Coding – read and push** adds `repository.write` and **Review only – read**
  adds `repository.read`. An enrollment API request without scopes grants
  neither. A signed-in runner with neither scope gets `403 repository-access-required`.
- **Lifetime.** A new runner credential expires 30 days after issue
  (`TaskServer:RunnerCredentialLifetimeDays`, `Security:RunnerCredentialLifetimeDays`).
  Rotation keeps the existing overlap: the new credential starts its own 30
  days and the previous one stays valid until its overlap deadline (Task
  Server) or until it expires or the Owner revokes it (monolith). In the
  monolith the Owner can issue a replacement in Settings > Access > Runners.
  Every authenticated answer
  to an expiring runner credential carries `X-Principal-Credential-Expires-At`,
  and the host logs a warning once a day in its last 7 days. Settings > Access
  and the credential inventory mark a credential as expiring within 14 days. A
  configured bootstrap secret file carries no expiry; rotate it through the
  file.
- **Migration.** Existing credentials keep working: a runner enrolled before
  this binding keeps all projects and its credentials keep no expiry. The
  Owner sees a notice for each ("Before binding", "No expiry"); the Task Server
  writes one `principal.expiry-migration-notice` audit entry and turns every
  already registered host into an explicit all-projects policy
  (`host-project-policy.migrated`). Narrow the projects and rotate each such
  credential to adopt the default.

### Per-attempt containment (SM-11)

Security-model Dossier SM-11 implements decision SM-D6 option H2 (one host,
separate users, per-attempt containers) and SM-D10 option A (no workflow
permission by default on attempt tokens). The executor code is in
[`runner/WorkContainers/`](../../../runner/WorkContainers/); the host setup is in
the [work-container section of the Linux runner guide](../setup/linux-runner-host.md#per-attempt-containment-by-default-sm-11).

- **Default after the canary.** `RUNNER_WORK_CONTAINER_MODE` defaults to
  `contained` on Linux (`off` elsewhere). Contained mode runs an attempt in a
  container only after `agent-host work-container proof` recorded a go
  verdict on the host (`rollout-verdict.json`); before that the process
  executor keeps running. `off` and `shadow` remain the operator rollback.
- **Fail closed after the canary.** With a go verdict, the
  `attempt-containment` capability becomes a claim requirement for coding and
  review. It is `unavailable`, and the Task Server refuses claims, when the
  service user can reach the runtime directly (`runtime-group-member`), the
  launcher is missing, the role image is not digest pinned, the work-zone
  egress policy is not applied and verified, or the container network is not
  a work-zone network.
- **One container per attempt, its own UID, only its repository.** Each
  attempt runs as a UID from 200000 to 265535 that no live attempt on the
  host holds, with a read-only root, all capabilities dropped,
  `no-new-privileges`, `--restart no` and a private tmpfs for secrets. A
  one-shot step without network, with only `CHOWN` and `FOWNER`, hands the
  fresh attempt volume to that UID. npm, NuGet and repository-mirror caches
  are per repository (`agent-cache-<cache>-<repository>-v<n>`), so no attempt
  sees another project's mirror or package cache.
- **Narrow launcher.** The host service user is not in the `docker` (or
  `podman`) group and has no sudo rule for the runtime. The host agent sends
  each runtime call as one JSON request to `/run/agent-work-launcher.sock`
  (root-owned, the service group, mode 0660). Socket activation starts the
  root-owned `/usr/local/sbin/agent-work-launcher` wrapper per connection,
  which checks root ownership of itself, its configuration and the agent-host
  release, then runs `agent-host work-container launch --stdio`; no setuid
  step is involved, so the daemon keeps `NoNewPrivileges=true`.
  `WorkContainerLauncherPolicy`
  admits only the executor's own calls: `agent-work-*` names, digest-pinned
  images, an attempt UID, the fixed entry, prepare and secret-injection
  scripts, volume or read-only bind mounts that pass the socket and
  provider-home deny list, and a network of the applied, verified work zone.
  Anything else, including `--privileged`, `--cap-add`, `-v`, host networking
  and arbitrary `exec` or `run`, exits 126 before the runtime runs.
- **Egress on every agent host.** The launcher refuses every container while
  the host has no applied and verified work zone, and contained mode defaults
  the container network to the zone's `agent-work`.
- **Attempt tokens.** Task Server mints a one-repository GitHub App token with
  `contents:read` (never `workflows`) per attempt after a one-use capability
  exchange bound to host, role, subject, attempt, lease, fence, epoch and,
  since SM-11, a project the host still holds (`project-not-bound`). It is
  injected through runtime stdin into the container's tmpfs. A sweep every
  15 seconds revokes the token of every attempt whose lease was released,
  completed, fenced or revoked, deletes the root copy, and records
  `revoked-at-completion`; renewal and new exchanges for that attempt are
  refused. Process-unknown attempts keep their token until re-adoption or
  the one-hour backstop.
- **Outside the container.** The launch plan refuses runtime sockets, provider
  homes (`.claude`, `.codex`, `.config/gh`), SSH, Git, cloud and kube
  credentials, and any secret-shaped environment name. Host enrollment
  credentials stay with the host agent; the attempt file carries no token.
- **No self-approval.** Task Server records the principal that claimed a
  coding attempt (`runs.claim_principal_id`). A review verdict is refused
  (`review-principal-is-coder`) when the review executor coded the delivery or
  the reporting principal claimed its coding attempt, and an authenticated
  caller that is not a runner principal cannot report a verdict
  (`review-principal-not-reviewer`). Review claims skip such deliveries
  (`coding-principal-excluded`). The monolith review plane refuses a report
  whose executor coded the delivery.
- **Probe.** `agent-host work-container probe` runs one attempt through the
  executor whose command tries to read the named host credential, provider
  login and other-project paths, find a runtime socket or a secret variable,
  see another repository's mirror, and connect to a non-allowlisted address.
  It writes `containment-probe.json` and exits non-zero unless every check
  passed.

Not yet contained: detached Claude and Codex coding and review sessions still
run as host processes, because provider root logins may not enter a container
and per-attempt provider tokens need the host provider broker gated by the
dynamic placement S5 concurrency proof. The policy records
`contained-default` for those roles, but the detached worker reports
`worker=process` in `executor-shadow.json`. Gate attempts need no repository
token; they receive their source as a bundle.

## Transport and exposed surfaces

### Stage 0 website access and deployment baseline (SM-D5 C)

The public website uses an identity-aware access provider that requires the Owner's second factor before any site path reaches Studio. Both public Caddy edge modes call the provider's `/verify` endpoint on every request and forward only a 2xx authorization result. The provider validates its own signed access session; client identity headers do not authorize a request. Origin-pull mTLS and the Docker firewall restrict the peer reaching Caddy. Studio username and password sign-in remains behind the access layer. In-product WebAuthn and TOTP are the later SM-8 slice, before public login. The private Caddyfile is for isolated network or loopback recovery only. [The website setup guide](../setup/studio-website.md) gives the provider contract and checks.

The reference Compose stack pins the API, frontend, and edge images by digest; each runs as UID 10001 with a read-only root, explicit writable bind mounts, all Linux capabilities dropped, and `no-new-privileges`. The API's `/tmp` is the disk-backed `$STUDIO_DATA_DIR/api-tmp` bind mount, because agent CLIs and build gates write scratch files there and a tmpfs would count against the API memory limit; the frontend and edge use a `/tmp` tmpfs. The setup script prepares writable mounts for that UID. `check-edge-config.sh` names a missing setting and checks the public access policy attestation and digest values in `.env`. Host security updates need a scheduled reboot window and post-reboot edge verification.
The ownership handoff uses the pinned edge image before the service starts. The deployment smoke resolves a real Caddy registry digest for this step and then runs the edge from that digest. Both Caddy containers have explicit XDG state directories and writable temporary homes; the private Caddyfile skips the local CA's attempted installation into the read-only container trust store. The baseline checker verifies these startup settings.

Backups use an authenticated encrypted CMS archive. The decryption key is in separate owner custody and is temporarily presented only for a restore. A weekly scratch restore proves that the recovered state accepts a full Owner or Operator sign-in with password and TOTP second factor, as a restored installation requires since AGT-3379, and publishes the `website.restore.signin` pass or fail signal. The baseline monitor alerts on repeated access login failures, each new access session, origin client certificate expiry, and a failed or stale restore signal. See the [backup and restore procedure](../setup/studio-website.md#backup-and-restore).

The networked profile refuses non-HTTPS application requests, except the
minimal `/healthz` liveness endpoint. It trusts at most two forwarded-header
hops from configured proxies. The reference Caddy deployment owns ACME renewal, redirects HTTP,
sets HSTS, caps request bodies, forwards WebSocket upgrades, and serves Angular
from the same origin as `/api` and `/hubs`.

Every networked Studio response carries a Content-Security-Policy with
`frame-ancestors 'self'`, `Cross-Origin-Opener-Policy: same-origin`, a minimal
`Permissions-Policy`, `X-Content-Type-Options: nosniff`, and HSTS with
`includeSubDomains`. Responses without a sandbox policy also carry
`X-Frame-Options: SAMEORIGIN`. The API
sets them in `StudioResponseHeaderPolicy`, registered directly after the
forwarded-headers middleware so short-circuits, rejections, unmatched routes
and exception-handler errors carry them too. API responses never get the shell
policy:

- Documents a browser can render (`text/html`, `application/xhtml+xml`,
  `image/svg+xml`, `text/xml`, `application/xml`), such as agent-written task
  files and wiki SVG assets, get
  `sandbox; default-src 'none'; style-src 'unsafe-inline'; img-src data:; frame-ancestors 'self'`.
  Stored markup gets an opaque origin and runs no script.
- Every other API response gets
  `default-src 'none'; frame-ancestors 'self'; base-uri 'none'; form-action 'none'`.
- The URL preview proxy and task result HTML keep their own sandbox policy and
  get no `X-Frame-Options`, because Studio frames those opaque-origin documents
  itself. The `/recovery` console has its own policy that allows only its
  inline script and calls to the Studio API.

The networked response middleware forces `Cache-Control: no-store` on all
`/api/*` and `/hubs/*` responses and on responses with a session cookie.

The website stack's frontend Caddy sends the shell policy
(`FrontendShellContentSecurityPolicy`) for the static Angular shell only. It
keeps `'unsafe-inline'` in `script-src`: sandboxed `srcdoc` frames inherit the
shell policy and run the inline scripts of repository HTML on their opaque
origin. Serving that HTML from a separate origin would allow a stricter shell
script policy.

Only the shell may use the microphone (`FrontendShellPermissionsPolicy`,
`microphone=(self)`) and connect to `wss://generativelanguage.googleapis.com`, for
the [voice conversation](../setup/voice-conversation.md) (AGT-5520, AGT-5595). API
responses, the control plane and the public demo keep `microphone=()` and no
foreign connection. An edge that serves shell and API sets the policy per path.

The first-owner bootstrap skips the installer code only for a direct loopback
connection. The decision uses the connection peer captured before forwarded
headers apply, so a forwarded `127.0.0.1` (for example a `CF-Connecting-IP`
value) never counts as loopback.

Anonymous API reads, mutations, client registration, Runner registration, hub
negotiation, and reconnects fail closed. Debug, internal probe, and filesystem
diagnostic endpoints are not mapped in the networked profile. Error details are
disabled. The health response is only `ok` and exposes no version, dependency,
workspace, or identity information.

### Operator decision stream and watcher lease (operator agent level OP-2)

The [operator agent level Dossier](../../operator-agent-level/index.html)
(decision OA-D2 option B) replaces board polling with a typed decision
stream that API tokens may read. SignalR stays closed to tokens.

- `GET /api/operator/decisions?after=<cursor>&limit=<n>` returns a snapshot
  and `GET /api/operator/decisions/stream` the same events as Server-Sent
  Events (`id` is the cursor, `event` the type). Both declare
  `project.read`, resolve as handler-filtered routes, and are open to human
  sessions, API tokens, and operator agent sessions. Each reader receives only
  events of the projects it may read. Installation-wide events (no project,
  for example a provider limit) need an Owner, an all-projects grant, or the
  local profile. `watcher.heartbeat` names no project data and every reader
  receives it, because the lease is per installation.
- `GET /api/operator/attention` returns current operator facts as
  `{ items, count }`. Card rows include the title and a review or escalation
  reason. It declares `project.read`, applies the stream's project scope, omits
  `watcher.heartbeat`, and publishes nothing. The Studio Needs you entry adds
  Dossier decision gates, backup and credential warnings from their existing reads.
  Its bell total equals the rows it shows. Decision facts are reused for up
  to one sweep interval.
- `GET /api/operator/attention/brief` returns the same person's waiting
  decisions, open Dossier questions, team decisions and decision requests of team
  members as short plain text, and the document answers of the last seven days
  with the step of their cards. It declares `project.read` and applies the same
  project scope; team decisions and requests of members appear only for the Owner. It starts no Git process and publishes nothing.
- Due sub-app reviews appear in `GET /api/operator/attention/brief` and
  `POST /api/operator/attention/detail` for the Owner only.
  `POST /api/operator/attention/sub-app-review` requires a human Owner with
  `workspace.administer` and checks `project.cards.write` on the Studio source
  project for either card choice. The demo blocks the write.
  `GET /api/operator/sub-apps/reviews` requires `project.read` and exposes
  the effective dates only.
- `GET /api/operator/projects/brief` returns the stages and numbers of the
  projects the person can read. It declares `project.read`, applies the same
  project scope to the totals, and starts no Git process.
  `PUT` and `DELETE /api/projects/{projectName}/success-measure` declare
  `project.settings.write`.
- `GET /api/operator/servers/brief` returns the load, the last backup and the
  running cards of every machine. It declares `project.read`. Like the hosts of
  the capacity route it shows a machine only to a reader with
  `workspace.operate` for the whole workspace; everybody else gets an empty
  list. The answer holds no address, user name or path, and no reason text of a runner.
- `GET /api/operator/watcher/lease` reads the lease. `POST` takes it, `POST
  .../lease/{leaseId}/heartbeat` renews it, and `DELETE .../lease/{leaseId}`
  releases it. The writes declare `project.runs.operate` with project
  bindings sufficing, so a viewer token or a viewer session gets 403. While
  a lease is active, a second `POST` gets `409 watcher-active` naming the
  holder actor, its session label, and its last heartbeat. A take-over needs
  `takeOver: true` in the body and is written to the control plane audit
  (`operator` stream, operation `watcher.lease.take-over`, the previous
  holder as target, its lease id and last heartbeat, and the given reason)
  before the lease changes; when that audit write fails, the take-over does
  not happen. Grants and releases are audited the same way.
- The publisher reads facts other features already decided and moves no
  card: lanes, open decision cards, quota waits and fallbacks from the card
  records, open watcher stall cases, red and isolating batches, the batch
  gate's pending-push age alert, and runner provider limits. Events, the
  published fact keys, and the lease live in `<TaskRepository>/.operator/`
  (`decision-events.jsonl`, `decision-facts.json`, `watcher-lease.json`) and
  hold no secret. Event reasons repeat the reason text of the underlying
  record.

### Push messages to registered phones (AGT-5446)

A person can register a phone for push messages about new questions and stuck
cards ([routes and rules](../operator-push-messages.md)). No
phone is registered at the start, and then the server contacts none of the
hosts below.

**What is stored.**

- `<TaskRepository>/.security/push-devices.json` has one entry per phone: the
  person and session, the endpoint, the two keys of the push subscription
  (`p256dh`, `auth`), name, mode, quiet time, time zone, the ids of the items
  that need no message, and the last success and error. Endpoint and keys allow
  a message to this phone. No route returns them and no log line has them; the
  log names the phone by its id and the status code.
- The private signing key (VAPID, ECDSA P-256) is the secret
  `AGENT_STUDIO_PUSH_SIGNING_KEY` in the workspace scope of the secret store.
  Only the platform can read it. After it is deleted or replaced, every phone
  has to register again.
- The file and the sealed key are part of the workspace backup.

**Which hosts the server contacts.** A registration comes from a browser, so
the server accepts only HTTPS endpoints on port 443 of these hosts and follows
no redirect:

| Host | Push service |
| --- | --- |
| `fcm.googleapis.com` | Google |
| `updates.push.services.mozilla.com` | Mozilla |
| `web.push.apple.com` and subdomains of `push.apple.com` | Apple |
| subdomains of `notify.windows.com` | Microsoft |

**What the push service learns.** The text is encrypted for the phone
(RFC 8291). The push service sees the server's address, the time and size of a
message, the public signing key and the product's repository URL as contact.
On the phone, mode `question` can show the title of one item on the lock
screen; mode `number` shows only numbers.

**When the browser subscription ends.** Signing out ends it before the session.
After an expired session the phone view registers it again only for the same
person, with the settings that person chose. When another person opens the phone
view in this browser, it ends the subscription, so messages stay off until that
person switches them on.

**Who gets a message.** The service builds each list with the current role
bindings of the person, by the same code as the attention list. A registration
belongs to one browser session, and an endpoint has one registration: when
another account registers the same endpoint, the
[earlier registration is deleted](../operator-push-messages.md#one-registration-per-endpoint).
Before each comparison the service deletes the registrations whose session or
permission ended. `Push:Enabled=false` stops the service and answers the
routes with 404, and the public demo never has them.

### Operator CLI studio-op (operator agent level OP-8)

`studio-op` ([setup](../setup/studio-op.md)) is a client of the routes above
and adds no route or permission. It enforces the client half of the
Dossier's guardrails in code:

- The bearer comes only from `~/.config/agent-studio/operator-token` or, when
  `studio-op.json` selects it, `operator-session`. The file must be a regular
  file of the user with no group or other access. There is no environment
  variable, no command-line option and no fallback between files; the retired
  `AGENT_STUDIO_API_TOKEN`, any token-shaped environment value and any
  token-shaped argument are refused before a request leaves. A token travels
  only over HTTPS or to a loopback address (exactly `localhost`, `::1` or an
  IPv4 address in 127.0.0.0/8), and only to the origin it belongs to: the
  config `url`, or the origin `studio-op login` recorded beside the session.
  `--url` and `STUDIO_OP_URL` cannot move it (`origin-mismatch`).
- Every line it writes passes through redaction of the loaded token, every
  Studio-issued token shape and bearer header values, so an answer that echoes
  a credential is not printed. Prompt, title and log text holding a
  token-shaped value is refused instead of sent.
- `studio-op login` (ES-3) sends no credential: it starts a terminal sign-in
  with its P-256 device key, prints the code, the link and a terminal QR code,
  and writes the session the Owner confirmed into `operator-session` (mode 600,
  through a temporary file and a rename) without printing it. It refuses plain
  HTTP to a non-loopback host. ES-4 keeps the signing key only in the resident
  agent memory and removes the retired ES-3 `operator-device-key.json` on login.
- `studio-op watch` keeps a local lock file (mode 600) next to the token file
  in addition to the server's watcher lease, and releases both on exit.
- `studio-op accept` refuses unless the latest review passed with proven build
  and tests, nothing blocks and no decision is open (OA-D5); the lane move then
  still passes the server's integration check.
- It has no Git, SSH or host execution command.

### Installation security view (AGT-3575)

Settings → Operations has the installation Security section. Project Operations pages link to it, and operator agents read the same
answer from `GET /api/security/posture`. The route declares
`security.posture.read`, a workspace permission held by the Owner and the
`operator-agent` role only; Admin, Developer, Viewer, and Product users and
tokens get 403, and the page then hides the section. The route lies outside
`/api/auth/*` and `/api/v1/*`, so an operator session reaches it as a T0
observe read. The public demo does not map it. Code:
`backend/Features/Security/Posture/`.

The answer is metadata only: no secret value, token hash or prefix, TOTP
secret, or recovery code. It has these fact sources:

| Source | What it reads |
|---|---|
| Exposure | profile, HTTPS requirement, `Security:PublicCloudflareEdge`, trusted proxy count, the sign-in client address health, and every route open to anonymous callers. The edge access layer, origin-pull authentication, and host firewall are not visible to the API and are reported as such; `check-edge-config.sh` checks them on the host. |
| Credentials | API tokens and Access-area service-account tokens (holder, role, scope, creation, expiry, last use, state), operator agents with live sessions, and the credential inventory (GitHub App, App installations, host tokens and keys, secrets, runner credentials, provider sign-ins). With a standalone Task Server, Studio joins its host inventory with local secret-provider and IAM metadata. |
| Second factor | each user's TOTP, passkey, and recovery code counts; Owner and Operator must have a factor. The local profile has no sign-in and raises no entry. |
| Versions | the server build identity, and per runner host its operating system, agent host release against the server (`HostReleaseDriftPolicy`), installed CLIs against the required version, and the container images the host reports. |
| Audit | chain verification, off-host forwarding, open audit alerts, refused bearer requests and refused secret writes of the last 7 days (grouped by actor), kill switch uses and drills, and break-glass windows. |
| Security cards | open cards (not Completed or Archive) tagged `security`. |

Every finding has a score from 0 to 100 and a rank by score, then due date.
Severity follows the score: 90 critical, 70 high, 40 medium, 20 low, below
that info. `actionSoon` marks what turns acute within 14 days, for example a
token or provider sign-in that expires within 14 days (70 to 84 by days left,
90 within a day), a host CLI below the required version (74), or a user
without a second factor (Owner 95, Operator 85, others 60). A token without
expiry scores 50, an expiry within 30 days 40. A source that does not answer
is named as unavailable instead of read as empty.

## Audit and credential handling

Remote claim, event, and completion records are appended under
`<TaskRepository>/.security/run-audit.jsonl`. Run records contain both the
initiating task owner or automation identity and the authenticated executing
Runner identity plus credential id. Security state and audit files are written
with owner-only permissions on Unix.

Each authenticated API-token call appends its token id, creator, method, route,
and response status to `<TaskRepository>/.security/api-token-audit.jsonl`;
other service-account calls go to `service-account-audit.jsonl` with the same
fields and the actor `service-account:<id>`. Refused calls are recorded too. Token values
and query strings are omitted from that audit. IAM changes go to
`iam-audit.jsonl`.

### Control plane audit chain (security model SM-1)

One writer records the control plane audit trail in
`<TaskRepository>/.security/control-plane-audit.jsonl` (D4 option A2). Each
line carries `sequence`, `at`, `stream` (`iam`, `service-account`,
`api-token`, `operator-agent`, `secret`, `run`, `kill-switch`, `operator`, `break-glass`), `actor`, `session`,
`delegatedBy`, `operation` (route or operation), `target`, `parameterDigest`
(`sha256:` over method, path, query, and body for bearer requests; over the
change details for IAM changes), `outcome`, the producer's full legacy record
in `details`, `previousHash`, and `hash`. The hash is SHA-256 over the stored
line without its `hash` member, so any changed byte, deleted, inserted, or
reordered line breaks the chain. The writer never edits or removes a line.
The IAM, service-account, API-token, secret, and run audits are routed
through it; their per-stream files above stay as read projections for the
existing readers.
The `operator` stream holds the watcher lease records of the operator
decision stream (`watcher.lease.grant`, `watcher.lease.take-over`,
`watcher.lease.release`); it has no per-stream file.

Forwarding: `AuditSinkForwarder` copies every entry, unchanged and in order,
to the configured off-host append-only sink and records the acknowledged
position in `control-plane-audit.forwarded.json`. It wakes on each append, so
entries normally leave within a second. The local chain is the queue: the
position moves only after the sink acknowledged a batch, so an unreachable
sink loses nothing. When the oldest unforwarded entry is older than
`ControlPlaneAudit:Sink:AlertAfterSeconds` (default 60) an acute
`audit-sink-unreachable` alert goes to the log and the operator feed; it
clears when the sink has caught up.

| Setting | Meaning |
| --- | --- |
| `ControlPlaneAudit:Sink:Kind` | `none` (default) or `https`. |
| `ControlPlaneAudit:Sink:Url` | Base URL of the sink; HTTPS required, plain HTTP only on loopback for a local relay. |
| `ControlPlaneAudit:Sink:AppendTokenFile` | File with the append-only bearer; read per call, so rotation needs no restart. |
| `ControlPlaneAudit:Sink:ReadTokenFile` | Optional separate read bearer for verification. |
| `ControlPlaneAudit:Sink:PollSeconds` | Fallback poll interval (default 5). |
| `ControlPlaneAudit:VerifyIntervalMinutes` | Verification interval (default 15). |

The HTTPS adapter sends `POST {url}/entries` with an NDJSON body of stored
lines and reads `GET {url}/entries?from=<sequence>&limit=<n>` back. The
endpoint, or the object store with write-once retention behind it, must
accept a sequence once, ignore a repeated identical sequence, and refuse
every change or deletion. Neither Studio nor the operator agent holds a
credential that can delete there.

Verification: `ControlPlaneAuditVerifier` captures the file bytes, the highest
sequence known to the writer, and the forwarded position together under the writer's
lock, then recomputes the chain outside that lock. A sink entry beyond
that snapshot's head is checked against a later local read, so entries
forwarded during verification do not prove local loss. If the entry is
absent locally, verification reads the sink tail before reserving its known
sequences for recovery. A failed tail read keeps the loss alert open and
defers anchoring. Recovery publishes the alert before probing the remote tail
and bounds each probe to 64 pages; pending recovery survives subsequent read
failures in the process. A broken chain, a sink that lacks a forwarded entry, or an entry
that differs raises `audit-chain-broken`, `audit-sink-gap`, or
`audit-sink-mismatch`. Alerts use the bus's `error` kind with `High` severity
and publish `audit.alert` facts in the unrestricted Owner's Needs you list. Delivery failure is
logged once as an error naming the audit alert.

A detected local break reports the affected sequence range, detection time
in UTC, and host/process identity. The writer preserves every existing byte
and appends an explicit `audit.chain-anchor` entry. Its `previousHash` and
`details.prefixHash` seal the exact damaged prefix; `details.previousSequence`
reserves every sequence known to have existed, and the anchor starts the
next segment. Concurrent appends are preserved in the sealed prefix; a change
to the captured prefix defers anchoring until the next check.
Subsequent verification checks that the sealed prefix is unchanged and
verifies the new segment. Its result explicitly says that earlier history
remains broken. A later change to that prefix or segment raises a new alert;
the same sealed break does not alert again after a restart. The anchor
persists the incident identity and its first observation time, so recovery
retries and restart preserve one owner notice. Forwarding keeps
the sink's old entries and continues with the recovery anchor. Recovered
history remains an Owner attention item, including after restart. An anchor
does not reconstruct missing actions or certify the damaged history.

A chain rewritten with valid hashes on the Studio host still fails against
the sink. The Owner sees sessions, their entries, the verification state,
and forwarding progress in Settings → Access → Operator activity
(`GET /api/auth/audit/operator-activity`, `POST /api/auth/audit/verify`).

Networked project repository candidate changes are recorded in the registry's
`RepositoryAudit` list in the same atomic write as the project URL records.

Known credential shapes and named authorization, cookie, and password fields
are redacted from Runner log ingestion. Production exceptions omit stack
traces. Plaintext session, enrollment, and Runner secrets are never persisted
and are returned only by their creation response.

## Protected publication and continuous security checks (SM-10)

SM-D3 option A keeps protected publication with the platform. Active GitHub
rules split universal integrity checks from the platform App exception.
`develop` and `main` reject deletion and non-fast-forward changes for every
identity. Release tags are immutable. Only the dedicated platform App creates
or advances a protected branch or creates a release tag. The integration
publisher requires a gated candidate for `develop`. The promotion train
requires full gate evidence on the commit already on `develop`, then signs
and publishes `main` and the tags as one transaction. The Release workflow
verifies the version tag against the platform's public signing allowlist.
See the [GitHub App setup](../setup/github-app.md#protected-repository-publication-sm-10)
and [promotion procedure](../develop-main-promotion.md#release-git-authority).

SM-D10 option A gives regular repository tokens only Contents and Metadata.
A delivery that changed workflow history needs the `changing-ci` card tag
and a human SSH signature over the repository, ref transition and exact
attempt. Verified transactions receive a dedicated one-repository token with
Workflows write for the push. The transport revokes it on exit. Changed
attempts or candidate ranges need new review. A retained fenced runner
result uses a separately signed, create-only publication of its result and
salvage refs. Integration still requires its own gate and approval.
Promotion relies on review at protected `develop` and requests Workflows write
only when the range from the current `main` tip to the gated candidate touches
workflow history. The atomic push checks that `main` still has that tip.

The release and nightly posture workflow checks full commit pins for external
actions and reusable workflows, SHA-256 pins for container jobs and Dockerfile
bases, active repository rules and bypass lists, HTTPS headers and certificate
trust and expiry, and the declared route permission inventory. Refresh nearby
pins with `python3 scripts/security/refresh-pins.py --write` and review the
diff as a CI change. The Compose edge's Caddy version changes through its
pinned image reference. Release checks preserve each status with the exact
commit and publish to Quality Studio through its SARIF sensor. A missing
check or unconfirmed Quality Studio import fails publication. See the
[website setup](../setup/studio-website.md#release-security-posture-in-quality-studio).

## Repository hygiene (Quality Studio sensors)

Quality Studio's `dependencies` and `gitleaks` sensors evaluate this checkout.
AGT-2991 brought both to a clean posture; keep them there.

- **Dependencies.** Runtime packages (Angular, `dompurify`, `@tiptap/*`, and
  the backend's `HtmlSanitizer`/`AngleSharp`) stay on patched releases. Build
  tooling is refreshed with `npm audit fix` in `frontend/`. Check with
  `npm audit` there and `dotnet list agent-taskboard.sln package --vulnerable --include-transitive`.
  Generate the frontend lockfile with `corepack npm install` from `frontend/`.
  Its `packageManager` declaration pins npm 11.21.1; the repository's
  `scripts/npm-frontend.sh` uses that version for automated installs and
  checks. The host's npm 10 can fail with `Cannot read properties of null
  (reading 'edgesOut')` while resolving optional peers or reject a lockfile
  generated by npm 11.
- **Secret scan baseline.** Synthetic test credentials are accepted narrowly
  in [`.quality/security/gitleaks.baseline.json`](../../../.quality/security/gitleaks.baseline.json),
  one exact `file:rule:line` fingerprint plus a `Note` per entry. Keep the fixture values
  obviously synthetic. Prefer the baseline over inline `gitleaks:allow`
  markers when the fixture file also contains private-key or token material,
  because the platform commit gate
  ([`CommitCandidateGate`](../../../backend/Features/Git/CommitCandidateGate.cs))
  scans the whole file on any edit and ignores gitleaks markers. A line shift
  in a baselined file surfaces the finding again, which is intended: re-review
  it and update the fingerprint.
- **Bounded reads.** Code that reads a file the reader does not control (CLI
  logs, JSONL ledgers, sidecars, agent-written `results/` files, sweep
  matches) goes through
  [`BoundedFileRead`](../../../backend/Shared/BoundedFileRead.cs) instead of
  `File.ReadAllText`/`ReadAllLines`. Whole-content readers refuse an oversized
  file; line readers keep the newest complete lines. A writer that updates a
  ledger row must keep working on an oversized ledger: read the newest window
  with `ReadTailLineWindow`, change the row there, and rewrite the file only
  from the window's `Offset`, so older rows keep their bytes. Never rewrite
  the whole file from a truncated window, because that deletes the older rows.

## Trust considerations in both profiles

- **Task folders are external to the product checkout.** The app reads and
  writes task folders below the configured central `TaskRepository`. Legacy
  watch-path configuration can still point at another directory, so a hostile
  or mistaken configuration could expose unintended paths.
- **CLI quota credentials.** Agents read their own auth state from disk (Claude session files, Copilot tokens). The app never reads or stores those secrets, but bugs in CLI drivers could conceivably leak prompts or session IDs into logs.
- **Markdown rendering.** Frontend renders Markdown for status, prompts, and now these security/architecture docs. The renderer is hand-written and avoids `innerHTML` for user input outside the dedicated editor; review it whenever you touch the markdown utility.

Deployment and rotation procedures are in
[networked-task-server.md](../setup/networked-task-server.md), and are exercised
by [`deploy/networked/rehearse-runbooks.sh`](../../../deploy/networked/rehearse-runbooks.sh)
with captured evidence in
[runbook-rehearsal-evidence.md](runbook-rehearsal-evidence.md). The detailed
target contract and lifecycle matrix are in
[distributed-agent-studio-target-architecture.md](../../concepts/distributed-agent-studio-target-architecture.md).

## Testing strategy as a project setting (ES-1)

`GET /api/projects/{project}/testing` requires `project.read`.
`PUT /api/projects/{project}/testing` requires `project.settings.write`, held
by the Owner and Admins of that project. Developers and Viewers cannot change
it. Project settings shows the strategy control to project Admins as well as
the Owner. A successful change still rebuilds queued review plans and uses the
asynchronous batch-gate handoff. The response transition and audit share the
old and new effective strategies captured under the settings mutation lock,
including when the requested strategy already matches.
Switching to post-merge testing stops pending full gates and cancels running
fallback gates without recording a failed test verdict. The handoff records
integration evidence separately from a full-suite pass.

For operator sessions, the catalogue operation `project.testing.set` is T2
with project scope. A session with read access to the project can request an
SM-5 approval for the exact strategy request. After the Owner approves with
step-up, repeat the same request with `X-Operator-Approval`; it runs once.
Send `X-Operator-Reason` with the stated reason, percent-encoded when needed.
The operator-agent role does not hold `project.settings.write`; this narrow
approval path does not grant that permission to other requests. The armed
`project.testing` elevated class can also admit this request; see ES-7 below.

Each strategy change writes one `project.testing.set` control plane audit
entry with actor, project, old and new strategy, and the stated reason for an
operator session. The settings service captures both values under its private
mutation lock, so concurrent writers cannot change the values used by another
request's audit entry. Operator attribution includes the session and delegating
Owner. Build profile, review package, security file, checkout and gate
capacity routes retain their existing authorization.

## Chosen operator session lifetime and renewal (ES-6)

ES-D5 L2, ES-D14 A, ES-D15 A and ES-D17 A are implemented working decisions.
Only an active Owner confirms a terminal sign-in today. Settings > Access >
Session limits stores the installation default (7 days), Owner limit (until
revoked), future Admin limit (7 days), and idle limit (24 hours, adjustable
from 1 hour to 7 days). Each agent has an optional additional limit. Saving
installation or agent limits consumes a fresh Owner step-up and writes an IAM
audit entry. All session limit routes are under the hard refusal for access
administration: no API token, service account, runner or operator token may
manage them, including during break-glass.

Confirmation offers 8 hours, 24 hours, 7 days, 30 days and Until revoked,
limited by the minimum of the confirming role, agent and binding limits.
Hardware devices add no limit. Memory keys allow at most 24 hours; the
unbound Settings path keeps its existing 1 to 8 hours. Until revoked is thus
available only to an Owner on a hardware device. Hardware provider support
remains opt-in and not yet verified on real hardware, as in ES-5. Studio
preselects the default clamped to the allowed choices, or a shorter lifetime
requested by `studio-op login --lifetime`. A terminal request cannot raise the
preselection above the installation default. The Owner's choice and the
limits at confirmation are saved. `chosenEnd` is null for Until revoked;
`expiresAt` retains its compatibility ceiling for existing clients.

The chosen end, idle end and session key certification are separate clocks.
A bound key is certified for 60 minutes. Ten minutes before that end the
resident signer generates a new key, signs the session id, new thumbprint and
time with its device key, and sends the statement with a DPoP proof from the
current key. Successful renewal replaces the thumbprint immediately and
writes `operator-session.renew` with binding kind and address. The old key
stops admitting requests. Renewal requires no second factor and never moves
`LastUsedAt`. The signer's status checks also do not count as activity.
Ordinary authenticated requests move the idle end; after the idle limit a
session with only renewals stops. Renewal refusal asks for `studio-op login`
and names `session-ended`, `renewal-device-key-missing` or `limit-lowered`
(or the specific DPoP refusal).

Renewal checks the chosen end, idle end, certificate, live device, enabled
agent, active confirming Owner with a second factor and kill switch. A lowered
limit that has overtaken the session's age ends it on renewal; raising a limit
never extends its confirmed end. Password changes or resets, disabling the
confirming person, removal of their last second factor, forgetting the device,
and explicit revocation of the confirming browser session end delegation.
Browser expiry and sign-out do not end the terminal session.

Settings > Access > Elevated sessions shows every live session with classes
or a chosen duration longer than eight hours. It names the agent, device,
binding, confirming person and time, chosen lifetime and end, last use,
address, idle end and renewal. End session, End elevation, Forget device and
End all elevated sessions take authority away without step-up or a confirmation
dialog. End elevation keeps T0 and T1. New-address renewal marks the row and
shows a quiet notice. The address history retains the latest 256 distinct
addresses. Live operator streams recheck at most every 15 seconds. Class
admission, rate limits and direct-action re-arming are implemented in ES-7 below.

After 30 days the installation security view shows “Elevated session running
30 days” with Keep and End. Keep postpones the next review notice by 30 days
without extending any lifetime or idle deadline. These are quiet notices,
not Needs you items.

Existing bound sessions without a recorded key certification end no later
than 60 minutes after confirmation and require a new terminal sign-in.
The kill switch also denies pending and confirmed sign-ins that have not yet
been collected, so a code from before the switch cannot issue later.

## Elevated action classes and arming (ES-7)

Decisions ES-D6 A, ES-D9 A and ES-D16 A are implemented. The code-owned
`ElevatedActionClasses` catalogue sits beside `OperatorOperationCatalog`.
Changing that catalogue is a T2 code change. No role gains permissions.
The Owner's terminal confirmation records `elevation.classes`, the confirming
Owner and persisted uses. Existing records without arming do not gain direct
authority on upgrade.

| Class | Mode | Limit | Availability |
|---|---|---|---|
| `cards.accept-override` | batch | 30 items/hour | Session lifetime; ES-8 supplies batch confirmation |
| `cards.archive-override` | batch | 10 items/hour | Session lifetime; ES-8 supplies batch confirmation |
| `project.testing` | direct-action | 6 requests/project/hour | 24 hours per arming, capped at session end |

An armed `project.testing` admits `project.testing.set` after project scope
checks, with a nonempty `X-Operator-Reason`. Without the class, or once its
arming lapses, the normal `approval-required` path applies. Batch classes do
not admit individual override calls; those keep the exact-request approval
path until ES-8. Rate admission is conservative: an admitted request uses a
slot even if its handler later refuses invalid parameters. Rates survive
restart and re-arming. The seventh request in the rolling hour returns
`elevation-rate-exceeded`. Three rate refusals within ten minutes remove all
classes, keep the ordinary session, and raise a persisted Needs you row.
End elevation acknowledges that row; a new sign-in is needed to regain classes.

Only an active human Owner with a fresh, single-use step-up can POST
`/api/auth/iam/operator-agents/{id}/sessions/{sessionId}/rearm` with
`{"classId":"project.testing"}`. This starts another 24 hours, capped at
session end. The agent cannot add classes or re-arm. There is no 60-minute
elevation window. Hourly device key certification remains a separate clock.
End elevation removes authority without step-up; End session and the kill
switch clear elevation as well as ending access.

Hard refusals precede classes, grants, approvals and break-glass: access,
grants, sessions, kill switch, break-glass management, secrets (including
metadata), production deployment and approval, catalogue, audit and
`workspace.administer`. The catalogue inventory checks that class operations
cannot name these surfaces.

Every elevated testing change writes old/new values, class, confirming Owner,
stated reason and instruction source, device thumbprint and arming id in the
hash-chained audit and a project operator feed entry with Undo. Studio masks
recognized credentials in the stated reason header before recording it. Undo is an
Owner-only POST to `/api/projects/{project}/testing/undo/{auditSequence}`;
it restores the previous strategy from that immutable record, replans queued
reviews, and writes an Owner audit entry referring to the original sequence.
It can be used once. Operator sessions cannot invoke Undo.

The header updates countdowns locally every 15 seconds. While the Owner's tab
is visible, it refreshes session facts once per minute without resetting the
Access loading state. It skips refreshes during agent reads or mutations and
stops automatic retries after an access refusal. Explicit Access actions still
reload their session facts immediately.

The Studio header shows live elevation and opens the same controls as
Settings > Access > Elevated sessions, including Re-arm with step-up, End
elevation and End session. The list shows classes, rolling uses by project
and arming time. The header's list link focuses that section after loading.
A quiet notice appears in the last hour before lapse.
On phones, authority and More navigation sit above the existing header actions
so the elevated controls remain reachable without overlap.
Operator activity can filter by agent, session and elevated actions, with
reason, stated source, device and arming details.
### Credential lifetimes and manual rotation plans (WI-1, 2026-11-28)

Settings > Credentials classifies each inventory entry as `short-lived` or
`long-lived`. A non-refreshable credential with a known issuer limit or recorded issuance
window of at most 24 hours is short-lived; other entries are long-lived. A provider login
stays long-lived when it can refresh an access token. Probe observations do not
claim a creation date or a real credential use.
A provider login is one entry per host and provider, whatever number of
roles on that host advertise it, and it carries the same kind as the host
registry's record for that login. An active registry record replaces the
advertised entry, so each login produces one set of warnings; an inactive
registry record does not hide a login the host still advertises.

The installation inventory joins Task Server host registry and principal
metadata with Studio's secret provider, external-store credential bindings and
IAM service accounts and operator sessions. It never resolves a secret value.
Rows show holder, target, creation date, recorded expiry (`none` when no expiry
is recorded), last known use, rotation interval and next due date. Unknown
creation and last-use dates remain unknown. A reported rotation due date wins;
otherwise the inventory reminder interval defaults to 90 days, anchored to the
last known rotation, creation, discovery, or a persisted first observation.
A whole-day interval between a reported rotation due date and its known
renewal, creation or discovery date is retained. Otherwise the interval remains
the labelled inventory default. This reminder plan does not claim that the
target has been rotated.

An hourly Studio sweep, including startup, sends the Owner operator-feed
warnings at 14 and 3 days before both expiry and due rotation. Persisted receipts
de-duplicate each deadline and threshold; failures retry, and delivery state survives
restart in the owner-only `.security/credential-lifecycle.json` metadata file.
Late discovery emits the applicable threshold. Removed or revoked credentials
and consumed enrolments do not raise lifecycle notices. The existing Task
Server credential-view reminders keep their separate thresholds and behavior.

This implements WI-D6 option A (`sichtbar-mit-ablauf`): stored credentials
remain a marked fallback where the target has no federation. Classification
changes no access grants. Federation, the issuer and automatic target rotation
remain later slices. See the [host setup guide](../setup/linux-runner-host.md#credential-inventory-and-rotation-plans-wi-1)
and [secret provider](secret-provider.md#credential-inventory-metadata-wi-1).

### Studio-enrolled runner credential renewal (AGT-4431)

In the networked Studio deployment, the Studio access store serves runner,
review and gate roles enrolled through Settings > Access. It opens automatic
renewal in the final third of each expiring credential's lifetime. The host
stages a private successor before sending its verifier with the current
bearer. The previous credential ends when the successor first authenticates,
or at its original expiry if the successor never proves. A repeated renewal
using a superseded credential is refused and audited as
`runner.credential-renewal-replay`. Revoking either generation ends its
chain. Revoking the runner ends all credentials for that identity.

Healthy automatic renewal suppresses expiry reminders. Access and the
credential inventory report current expiry, last renewal, the next window,
failures and refused reuse. Standalone Task Server principals use their
management rotation workflow. Studio Owners can change the per-runner policy
in Access or through the
[per-runner renewal API](../setup/networked-task-server.md#per-runner-renewal-api).
See the [host enrollment guide](../setup/networked-task-server.md#automatic-credential-renewal)
for the installation switch, rollout and recovery after missed expiry.

<!-- append-only:security-overview:end -->

## Operator batch confirmation (ES-8)

ES-D9 A, ES-D10 A and ES-D11 A are implemented: a live operator session with
`cards.accept-override` or `cards.archive-override` submits 1 to 25 typed items
to `POST /api/auth/operator-session/batches`. Every item supplies a card, target
lane, project and written reason; acceptance items supply a one-line review
reservation. Studio displays the recorded review concerns when available.
The instruction source is descriptive, never authority. Project bindings and
the class are checked on submission and again at execution.

Acceptances require Human review, an integrated delivery and a completed review.
Archive overrides require a completed card and refuse a delivery on the integration or release branch, including
partial per-commit membership, and fail closed on unavailable reachability.
A card whose archive discards no work is refused from the batch with a pointer
to the routine archive (AGT-4743). Existing move, completion and archive
guards still apply. Nonqualifying items remain visible with a refusal that
names the real cause and its fix (for example a missing role binding of the
operator agent for the card's project) and cannot be selected. **Select all**
selects every qualifying item. The batch keeps the trust class of the stated
source (`instructionSource`) and, as `instructionSourceText`, the one-line text
the agent sent, redacted and at most 300 characters; the sheet shows both. Qualifying items start selected. Card links open in another tab so the selected set stays in the sheet. Each batch expires after
30 minutes. Needs you class `operator-approval.pending` counts pending batches
and pending single approvals, one row per request, and clears on decision,
expiry or loss of the session's class. Feed and optional push links open the
same confirmation sheet in Access.

The Owner can deselect items and confirm the remainder with one fresh passkey
or authenticator step-up. Studio records the single-use decision before running
items sequentially through the guarded move path. A snapshot of the card,
review and integration evidence is rechecked under the claim gate. Changed
cards, deselections, refusals and execution failures carry individual results.
Each executed item's timeline names the operator session, Owner approver,
batch id and written reason. The elevated-only activity view includes each item's
class, batch id, device thumbprint, reason and result. Class hourly limits count items (30 acceptances,
10 archives). Revocation or ending elevation prevents later items from running.
Rejected or expired batches execute nothing; confirmation cannot be replayed.
After an interruption Studio does not replay a confirmed batch; inspect each
recorded item result and its card timeline before submitting again.
If the confirmation audit fails after the decision is saved, Studio executes no
items and reports the batch as confirmed with interrupted items skipped. The
saved decision remains single use, including after the audit sink recovers.
Studio persists each move result before appending its batch audit entries.
An audit append failure is logged as an error and does not change an executed
item to skipped or stop the remaining items. Inspect the card timeline and
server error log when reconciling missing audit entries.

Read results with `GET /api/auth/operator-session/batches/{id}` using the same
session and device proof. Studio performs execution; the agent never receives
an Owner credential or an approval it can replay against arbitrary routes.
The single-request SM-5 approval path remains available for other T2 requests.

Batch submission accepts at most 64 KiB and 20 pending batches per session.
Stored batches older than 30 days are pruned when another batch is submitted;
card timelines and security audit records retain their existing retention policy.

## Routine archive (AGT-4743)

Owner decision of 06.12.2026: archiving is a routine operation for the
operator role. This section supersedes the earlier statements that a plain
move into Archive is not catalogued.

Owner decision of 02.01.2027 (AGT-5883): archiving is not an Owner matter.
Operator principals archive every card with a written reason, cards with
unintegrated delivery included. This replaces the exception of AGT-4743.
`card.archive-override` is `free` by default and has no floor; a level the
Owner stored still wins. Acceptance without green evidence
(`card.accept-override`) keeps its default and its floor `click`.

- **Who.** An API token with the role `operator`, an operator agent session,
  since AGT-5016 a team member's occurrence session (see below), and since
  AGT-5883 a service account with the Admin or Operator agent role in the
  card's project. For a token or session the plain move into Archive is the T1
  operation `card.archive` (project scope) and runs at the Owner's level. People
  keep their move path: an Owner or Admin sends `archiveOverride: true`.
- **What.** `POST /api/tasks/{id}/move` or `PUT /api/tasks/{id}/state` with
  `{"targetState":"7-archive","reason":"..."}`. An operator principal needs no
  `archiveOverride`; the flag changes nothing for it at level `free`. The
  reason is one line of 8 to 500 characters; otherwise 400
  `archive-reason-required`. The lane change timeline row names the actor and
  the reason, and Studio appends a `did` entry to the operator log.
- **Unintegrated delivery.** When the delivery guard would refuse the archive,
  or Git reach is unavailable, the level of `card.archive-override` decides. At
  `free` the card is archived at once, from any lane, as an archive override.
  The `archive_override` event, the row in `.audit/archive-overrides.jsonl` and
  the operator log name the actor, the reason, the integration status and the
  delivery ref, and no approving Owner. The guards for a live run, an active
  batch member, a decision card and an attention lease still apply. If the
  evidence cannot be written, the card returns to the lane it came from. The
  branch sweep in reclaim mode may delete the result refs of an archived card
  after the project's result window (30 days by default).
- **Raised level.** At `click` or `second-factor` the move is refused with 409
  `archive-needs-owner`. For a Completed card the answer has `requested: true`:
  Studio stores the request on the card (`archiveRequest` in `task.json`,
  timeline event `archive_requested`) and lists it in the attention view as an
  operator approval (`operator-approval.pending|archive-request|...`) linking
  to the card. The Owner confirms it on the card detail with one click, which
  sends an archive override (`archiveOverride: true`) with the operator's
  reason and requires `project.cards.override` like every override. No terminal
  sign-in and no batch are needed. A request older than the card's current
  lane entry is dropped.
- **Never-delivered cards.** A card in Backlog, Preparation, Orchestrator prep
  or Ready whose integration status is `no-branch` passes the delivery guard
  for every caller, people included; before, the guard refused it as
  `integration-pending` because a queue-lane card has no board projection.
  A queue-lane card with attributed but unintegrated commits stays refused.
- **Batch status read.** `GET /api/auth/operator-session/batches/{id}` no
  longer answers 500 when recording the session use cannot be saved; the read
  answers and the idle clock does not advance for that request.

- **Team members (AGT-5016).** Owner decision of 13.12.2026: archiving is not
  sensitive, so a team member's occurrence session (service account origin
  `team-member`, actor naming the team member and its session, header
  `X-TeamMember-Occurrence-Id`) archives by the same rule: the same one-line
  reason (400 `archive-reason-required`), the same 409 `archive-needs-owner`
  refusal and recorded request for the Owner, and the same timeline row and
  `did` operator log entry, both naming the team member as actor. While the
  Owner keeps `card.archive` at level `free`, the access middleware admits a
  team member's `card.archive` without a standing grant, as for an operator
  token or session; at a raised level the team member keeps its grant path,
  which holds no archive, so the request is refused with `grant-required`.
  Since AGT-5883 its plain archive discards unintegrated delivery at level
  `free` too. The explicit `archiveOverride` flag (T2) and acceptance stay
  refused to a team member.
- **Service accounts (AGT-5883).** A service account with the Admin or Operator
  agent role in the card's project follows the same rule on the archive path
  only; its other operations keep their admission. It passes no level gate in
  the access middleware, so for unintegrated delivery the stricter level of
  `card.archive` and `card.archive-override` applies, and a raised level answers
  `archive-needs-owner`. A service account without such a role stays outside the
  rule: the delivery guard refuses unintegrated delivery with 409
  `integration-dead-end`, and `archiveOverride` needs `project.cards.override`.
- **The flag never lowers a level.** When the Owner raises `card.archive`, a
  token's or session's `archiveOverride` waits at that level as well.

`OperatorApprovalFlowTests` cover the token archive with its reason and
restore, the refusal and Owner confirmation, the session grant, the batch
refusal texts and source text, and the batch read regression; its
`TeamMemberArchive` part covers the team member archive with and without a
reason, the `archive-needs-owner` refusal, the raised level, and a plain
service account that stays outside the rule; its `FreeArchive` part covers
  every principal and lane at level `free`, the raised levels, a service account
  without the role, the Owner's override, and the live run guard;
`DeliveryLanePolicyTests` cover the never-delivered rule;
`OperatorOperationCatalogInventoryTests` cover the catalogue entry.

### Workload identity issuer (WI-2)

An enrolled Studio Runner requests a JWT-SVID with
`POST /api/runner/workload-identity/token` and a JSON body containing
`target`, `audience` and `workload`. It authenticates with its Runner bearer
or its [host X.509-SVID](#host-identity-with-mutual-tls-wi-7). Studio matches the exact audience against the named target's
allowlist. The workload object takes one of these forms:

| `kind` | Required workload fields | Authority and SPIFFE subject |
|---|---|---|
| `task-run` | `taskKey`, `attemptId`, `leaseId` | The Runner has lease scope and holds that exact live coding lease. The subject is `spiffe://<td>/run/<project>/<card>/<attempt>`. |
| `review-attempt` | `taskKey`, `attemptId`, `leaseId` | The Runner has lease scope and holds that exact live review lease. The subject uses the same run path with the review attempt ID. |
| `deploy-job` | `project`, `jobId`, `leaseToken` | The Runner has deploy scope and matches the host of the claimed job. A production job also needs the persisted approval of its linked deployment. The subject is `spiffe://<td>/deploy/<project>/<environment>`. |
| `host` | None | Studio uses the enrolled Runner ID from the credential and requires lease, deploy, gate or release scope. The subject is `spiffe://<td>/host/<host-id>`. |

Run and deploy calls also require the Runner credential's project binding.
Studio uses the registry project ID when available and the canonical card
key when present. Legacy SPIFFE path segments outside the unreserved
character set, or equal to a dot segment, use a leading `~` followed by the
lowercase hex encoding of their UTF-8 bytes.

The no-store success response contains `token`, `expiresAt` and `keyId`.
The RS256 JWT contains `iss`, `sub`, the single requested `aud`, `iat`,
`exp` and a fresh `jti`. It expires in at most ten minutes. Studio adds
`studio_project`, `studio_environment`, `studio_release`, `studio_card`,
`studio_run` and `studio_approval` when the authoritative record supplies
them. `studio_run` is the attempt ID for coding or review and the job ID
for a deploy. Deploy card attribution uses the linked incident card or a
release with exactly one card. Approval identifies the recorded approver.

Refusals use a JSON `error` code. A malformed workload returns 400
`workload-invalid`. Missing Runner authentication returns 401
`runner-authentication-required`. The 403 codes are `runner-scope-denied`,
`runner-project-denied`, `workload-lease-invalid`,
`workload-identity-denied`, `production-approval-required` and
`audience-denied`. The networked profile requires TLS and returns 426
`https-required` for cleartext. Setup, signing and audit failures return
503 with `issuer-disabled`, `issuer-unavailable` or `audit-unavailable`.
Existing Runner and deploy credentials and leases use their established
contracts. Callers opt into issuance by making the new request.

The control plane appends one `workload-identity-issue` entry per issuance
decision before it returns the response. It records the authorized subject
and audience, lease ID or job ID, and the expiry and key ID when issued.
An unrecognized audience is represented by its digest. The entry carries
the refusal code when applicable. It contains neither the JWT nor a deploy
lease token. If the audit append fails, Studio withholds the JWT.

GET `<issuer>/.well-known/openid-configuration` returns the configured
issuer and the `jwks_uri` at `<issuer>/jwks.json`. Both reads are anonymous
on Studio. The JWKS lists the public RSA verification parameters and key IDs.
The next signing key becomes available in the JWKS at least 24 hours before
activation. Studio retains the old public key through the latest expiry
recorded before rotation. See the [issuer setup](../setup/networked-deploy.md#workload-identity-issuer).

### Workload identity publication and trust setup (WI-3)

The public Studio edge forwards anonymous GET and HEAD requests for
`<issuer-path>/.well-known/openid-configuration` and `<issuer-path>/jwks.json`.
These two reads bypass the interactive session check. Origin-pull TLS and the
edge's other admission controls still apply. Discovery returns `issuer`,
`jwks_uri`, `subject_types_supported: ["public"]`,
`id_token_signing_alg_values_supported: ["RS256"]`, and
`response_types_supported: ["id_token"]`. The JWKS returns `keys` with
`kid`, `kty: "RSA"`, `alg: "RS256"`, `use: "sig"`, `n`, and `e`.
Both serve `Cache-Control: no-store`, and HEAD has no response body.
Studio refuses cleartext in the networked profile with 426 `https-required`.
Configure the matching edge path, or map a writable publication directory
to the operator's HTTPS host when Studio is private. Studio writes the JWKS before discovery and
replaces each file atomically. Publication is retried at startup, at the
five-minute rotation sweep and during signing and JWKS reads. With static
publication, the next key cannot sign until 24 hours after successful export
to the configured destination. Keep the two URLs reachable throughout
rotation. A failed export fails signing and JWKS reads with
`issuer-unavailable` until the directory is writable again.

`GET /api/projects/{projectName}/workload-identity/targets` requires
`project.settings.write`. It returns an array with one row per configured
target audience for the project. Each row has `id`, `kind`, `environment`,
`issuer`, `subject`, `audience`, `probeConfigured` and `setup`
(an array of `{ label, text }`). `id` and `audience` are the exact inputs
for the probe. `project-not-found` returns 404. A disabled issuer or a project
with only pre-WI-3 audience allowlists returns an empty list. Project Settings
uses the setup blocks as copyable provider configuration. Targets configured
for inline JWKS have an additional public key export. Studio records a
pending Owner feed notice when it stages each new signing key, and retries
delivery after failures. The notice asks the Owner to upload the current
JWKS before that key starts signing.

`POST /api/runner/workload-identity/probe` accepts the WI-2 issuance body and
Runner bearer. For this stage the workload must be a live claimed deploy job
whose project and environment match the configured target. Production jobs
require recorded approval. Studio returns the WI-2 refusal codes for failed
issuance and also returns 400 `probe-target-unconfigured` for missing
exchange settings or 403 `target-workload-mismatch` for the wrong subject.
The networked profile requires TLS for both new operations. Their
responses carry `Cache-Control: no-store`.

After issuance, the probe submits the JWT directly to the configured target
and returns HTTP 200 with `{ accepted, reason, targetStatus }`.
`targetStatus` carries the target HTTP status, or `null` if no status was available. `reason` is
`accepted`, an allowlisted provider error code, `target-http-<status>`,
`target-redirect`, `invalid-target-response`, `target-timeout`, or
`target-unreachable`. Provider descriptions and unknown reason strings are
discarded because they can echo credentials. Kubernetes verifies the
authenticated username via SelfSubjectReview. The assertion and any
returned credential remain in memory during the request. Studio never returns
or stores either credential from the probe. The issuance decision is audited
through the existing WI-2 authority. Deploy and run adapters select their
own credentials independently of the probe. See the [publication and provider setup guide](../setup/networked-deploy.md#publish-workload-identity-metadata-and-configure-target-trust).

### Federated deploy credentials (WI-4)

Studio selects a federated target by the stable project ID and declared
environment. The deploy claim freezes the target ID, exact deploy audience,
and public provider settings for that job. Its `credentialMode` is
`federated` and `credentialLifetime` is `short-lived`. A runner advertises
`federatedDeployCapability: "federated-deploy-v1"` when claiming. Older runners
leave federated jobs queued. Reclaims keep the original binding and replace
the lease token. The default `stored-secret` mode is `long-lived`. Stored
targets use their established deploy and inventory paths, including holder,
expiry, rotation plan and warnings as described in WI-1.

After verifying release provenance, the deploy runner sends the claimed job
ID and lease token to the WI-2 issuance endpoint. Studio matches the exact
target and audience against the claim, returning 403
`target-workload-mismatch` on a mismatched binding. The same endpoint keeps
the live host and project checks and returns 403
`production-approval-required` before signing for an unapproved production
job. Project Settings displays the credential mode and lifetime returned by
the WI-3 target list.

The runner sends the signed Studio assertion only to the selected exchange
or Kubernetes API. AWS requests a one-hour role session and uses a signed
EKS authentication request. Google Cloud exchanges the file-backed external
account assertion and impersonates the configured service account for up
to one hour. Azure uses the assertion with the configured Entra application
and AKS scope. The runner rejects provider-reported cloud credential
lifetimes above one hour. Self-managed Kubernetes receives the Studio JWT
directly. Target calls use HTTPS and reject redirects. The runner keeps the
JWT in its private temporary directory and closes and deletes it on exit.
Exchanged credentials are held only in memory and sent to the endpoints
that need them.

A target authentication rejection reports `federation-token-refused`.
Runner reports retain only allowlisted issuance and federation outcome codes.
Provider bodies and credentials stay out of logs, audit records, job
reports, and result files. A failed exchange never triggers stored-secret
authentication. See the [claim and report contract](../../system/contracts/deploy-host-api.md#federated-deploy-claims)
and [federated target setup](../setup/networked-deploy.md#federated-deploy-targets).

### SSH deploy certificates (WI-5)

An SSH target can use `certificate` or `stored-key` in the installation's
deploy target settings. The latter is the long-lived default for existing
targets. In certificate mode, a claimed deploy job holds one ephemeral
Ed25519 private key in a private temporary directory. Studio signs the
public key with the host CA after the WI-2 checks for Runner scope, project,
live lease, matching host and recorded production approval. The configured
deploy login is the sole principal. The certificate has no extensions and
expires five minutes after issuance. Its key ID contains the job ID and a
unique certificate ID. The runner refreshes the certificate when a new
connection needs more time and deletes the job's key directory on exit.
OpenSSH reads the ephemeral identity with agent use and ambient SSH config
disabled.

An operator with the existing host certificate grant can request a server
certificate using `kind: "deploy-host"` at `POST /api/hosts/{id}/certificates`.
Studio signs the enrolled target's configured Ed25519 host public key for
that target ID only. The server certificate lasts up to 30 days and is
limited by any active break-glass window. The runner requires the matching
host certificate and CA, or a pinned host key if the target explicitly uses
`known-hosts`. A trust failure ends the connection. Revoke either SSH
certificate by its receipt ID through the existing host KRL route. The deploy
runner uses the current KRL when it obtains a certificate. Target Operations
Agents distribute the KRL used by `sshd` to revoke deploy logins.

Studio appends `deploy-ssh-certificate-issue` to the hash-chained run audit.
Each issuance records job ID, principal, validity, key ID and receipt ID.
Operator host signing records the corresponding target ID and signature
metadata in `deploy-ssh-host-certificate-issue`. The audits omit certificate
bytes and credentials. Studio withholds the response when audit persistence
fails. See the [deploy host API contract](../../system/contracts/deploy-host-api.md#ssh-certificate-issuance)
and [SSH target setup](../setup/networked-deploy.md#ssh-deploy-certificates).

### Model API workload identity (WI-6)

Studio-managed remote coding claims include `runSpec.federatedProviderAuth: true`
when the resolved provider has a project target configured with
`AttemptAuthMode: federated`. An omitted flag retains the host API-key or
subscription login path. Federated claims require an enrolled Runner and a
fresh `provider-federation:api` capability advertisement. This configuration is
for API-billed organisations. The host can keep its existing credentials
for other projects during migration.

`POST /api/runner/workload-identity/provider/{provider}` accepts a Runner
bearer and `{ workload: { kind, taskKey, attemptId, leaseId } }`. Supply
`anthropic` or `openai` as the provider. Studio selects the target from the
live attempt's project. The no-store response contains `mode: default`
when the project has no federated target for that provider. A federated
response contains `mode: federated`, `target`, `audience`,
`lifetimeSeconds` and the configured public provider IDs or HTTPS endpoint
metadata. A malformed, ambiguous or disabled federation configuration
returns 503 `provider-federation-unconfigured`. A mismatched or ended lease
returns the WI-2 lease refusal with HTTP 403. The Runner uses the returned
`target` and `audience` with that same workload on the existing WI-2
`/api/runner/workload-identity/token` route. Federated targets require a live
attempt from the configured project. Every successful issue has a fresh
`jti` and a ten-minute lifetime. The existing deploy probe remains available
for targets used in the deploy flow.

The Linux Runner uses a private attempt directory on verified tmpfs for
the CLI home and identity delivery. It supplies Claude Code's native
federation with a fresh assertion on each token-file read and gives its
credential cache a read-only directory. Codex calls a
Runner helper over an attempt-local socket. The Runner requests and stages
a fresh assertion before exchanging it, then deletes the assertion file
and returns the provider credential directly to the helper. Anthropic
uses the RFC 7523 JWT bearer grant. OpenAI Platform requires the RFC 8693
exchange grant. Studio never returns a provider access token. The daemon
ends issuance on lease loss, and provider access already issued expires at
the provider. The default provider lifetime is ten minutes and the
supported maximum is one hour. The provider must enforce its configured
lifetime. The OpenAI helper refuses tokens reporting a longer lifetime.

The Runner logs the attempt's mode, CLI and names of removed inherited
credential variables. Federated attempts use an empty CLI home and bypass
host credential links and copied settings. The default login inventory
and host credential probes retain their existing purpose. See the
[provider setup guide](../setup/networked-deploy.md#federate-model-api-access-for-coding-attempts).

### Host identity with mutual TLS (WI-7)

Networked Studio and authenticated standalone Task Server installations can
issue an X.509-SVID to an enrolled runner or gate host. The host generates a
P-256 key pair. It sends a PKCS#10 certificate signing request containing
the public key and a signature that proves possession. The private key
stays in an owner-only file on the host.

**Issuance and renewal.** Send `POST /api/v1/runner/host-certificate` over
HTTPS with `Content-Type: application/json` and `signingRequest` containing
a signed P-256 CSR in PEM. Standalone Task Server also requires its usual
`X-Task-Protocol-Version` header. Authenticate the first request with the
host's current bearer. Renew using mutual TLS with the current unexpired
certificate. The 200 response has `Cache-Control: no-store` and a single
`certificate` field containing the public leaf certificate in PEM. Use
that leaf with the locally generated key on subsequent TLS connections.
The issuer derives host ID, scopes and projects from the enrolled
principal and assigns one URI SAN, `spiffe://<td>/host/<host-id>`, with a
lifetime of 24 hours. The runner requests a fresh certificate and key from half-life on
its next server call. The issued leaf and key are replaced together, and
new requests use a new connection pool. A failed renewal keeps the current
certificate until expiry and retries from the next eligible request after
one minute.

**Binding and refusals.** Studio uses its enrolled runner ID. Task Server
uses the host ID established by enrolment or the first SM-9 registration.
Each server matches the signed URI SAN to the live binding of the enrolled
principal and enforces the same scopes, role and project rules as for
bearer calls. Authentication checks the certificate's validity and the
principal on every protected request, including requests on an open TLS
connection. Revoking the Studio runner or its issuing credential chain,
retiring the Studio runner, or revoking the Task Server principal ends
certificate access and renewal immediately. Host-ID mismatches are refused
by the same SM-9 checks. A failed TLS validation can end the connection
before HTTP. An invalid or revoked certificate on an established connection
receives 401. Issuance over HTTP receives 426. An invalid CSR receives 400
`host-certificate-invalid-request`. Task Server requires at least one of
the enrolled role's run, review, event-write or repository-write scopes.
It returns 403 `insufficient-scope` if that scope check fails,
`host-certificate-runner-required` for another principal kind, and
`host-certificate-unbound` for a runner without a bound host.
A disabled or unavailable
authority returns 503 `host-certificate-disabled` or
`host-certificate-unavailable`. Issuance is recorded before the public
certificate is returned. Audit entries carry the subject, serial and
expiry as metadata.

**Trust and migration.** Enable a native HTTPS listener and set
`HostCertificates:AuthorityFile` to an owner-only path outside the server's
application data. The issuing key is separate from the server TLS key and
JWT signing key. Studio follows the WI-2 trust domain. Task Server uses
the configured `WorkloadIdentity:PublicHostName` or its installation ID.
Each issuer trusts its own host certificates. HTTP proxies can continue
to serve bearer clients. Mutual TLS clients connect directly to the
issuer's TLS listener or through a TCP passthrough. Bearer credentials
continue to work for enrolled hosts during migration. The Owner's
`GET /api/auth/runners` in Studio or the management principal listing
`GET /api/v1/management/principals` in Task Server includes the last
accepted `authenticationMode` per runner (`bearer`, `certificate`, or null
before an observation). See the [host setup and recovery procedure](../setup/networked-task-server.md#host-identity-with-mutual-tls-wi-7).

### Hosted app runtime identity (WI-8)

WI-D7 A keeps deploy-time delivery as the default. An edge container can
opt in with `runtimeIdentity: true` in its approved hosting snapshot. Its
desired state carries that flag and an empty `secretRefs` list, and its
deploy lease grants no app secret values. The one app service in a project
environment has subject `spiffe://<td>/app/<project-id>/<environment>/app`.
The managed database host path remains restricted to generated database
credentials for provisioning PostgreSQL.

**Host issuance.** The enrolled run-target host sends
`POST /api/runner/workload-identity/app` over HTTPS with its Runner bearer
or enrolled host X.509-SVID and JSON `{project, environment, artifact, publicKey}`. The artifact is the
exact deployed digest and `publicKey` is a base64-encoded RSA-2048
SubjectPublicKeyInfo generated for this request. Studio checks the deploy
scope, project binding, host placement and the opted-in, claimed or deployed
snapshot. A retained previous revision can obtain an identity during a
local crash rollback. A different host, an inactive placement or no eligible
snapshot gives `403 app-deployment-denied`. Missing or invalid Runner credentials give
`401 runner-authentication-required`. An invalid recipient key gives
`400 app-recipient-invalid`. The app identity issuer is disabled in public demo.

The success response is a JSON envelope with base64 fields `wrappedKey`,
`nonce`, `ciphertext` and `tag`. The host decrypts the ephemeral key with
RSA-OAEP-SHA256 and the JWT-SVID with AES-256-GCM using a 12-byte nonce and
16-byte tag. The issuance audit stores the subject, audience, job, expiry,
signing key ID and outcome. The response and audit omit the bearer value.
WI-D5 A supplies a 24-hour lifetime. The host refreshes from the midpoint
and keeps its last valid file if Studio is unavailable. The app receives the
path through `IDENTITY_TOKEN_FILE` in a read-only directory mount on tmpfs
or ramfs. Confirmed stop or removal deletes the token file. An already issued
token can remain valid until expiry at a federated provider.

**App resolution.** The app sends HTTPS
`POST /api/workload-identity/app/secrets/resolve` with its JWT-SVID as the
bearer and JSON `{name}`. Studio verifies the signing key, issuer, exact app
audience and subject, lifetime, host and deployment. The request names a
secret from the deployed environment. Studio supplies the matching approved
reference to the secret provider, which applies the usual scope, version and
revocation rules and audits metadata. A missing binding gives
`403 reference-not-bound`, an invalid or no longer deployed identity gives
`401 app-identity-denied`, and the authorized success response is
`200 {value}`. Both operations use `Cache-Control: no-store` and return
`426 https-required` for HTTP. The default audience is `studio:app-secrets`.
App secrets are accessible during startup health checks, so a release can
wait for them before traffic switches. See the [app setup](../setup/networked-deploy.md#enable-runtime-identity-for-an-edge-app)
and [cloud database IAM flow](../hosted-data/README.md#cloud-database-iam).
