# studio-op: the operator CLI

`studio-op` is the official command-line client for operating Studio. A
coding-agent CLI session (Claude Code or Codex) and the Owner in a plain
terminal use it the same way. It calls the documented operator routes
([operator API reference](../operator-api.md)) and adds no route of its own.
The token file, output redaction, the one-watcher lock and the acceptance
check live in its code, not in prompt text. Decision record: the
[operator-agent-level Dossier](../../operator-agent-level/index.html), OA-D1
option B (official CLI over documented REST plus one portable skill) and OA-D5
(accept only with green evidence and no open decision).

The portable [operator skill](../../../.agents/skills/operator/SKILL.md)
teaches the runbooks in terms of these commands.

## Install

`studio-op` is a Node script with no dependencies beyond Node 22, the
repository toolchain (`.nvmrc`). It lives in `tools/studio-op/`.

Install it for the OS user that runs the operator agent (see
[operator agent setup](operator-agent.md), step 2: its own user, without your
SSH keys):

```sh
# From a checkout of this repository, as the agent user:
npm install --global ./tools/studio-op
studio-op --version
```

Without a global install, run `node tools/studio-op/studio-op.mjs` in
place of `studio-op`.

On Windows 10 and 11, use Windows PowerShell 5.1. The CLI uses
`powershell.exe` for file ACL checks and the resident signer pipe.

```powershell
npm.cmd install --global ./tools/studio-op
studio-op.cmd --version
```

Use `studio-op.cmd` for the examples below when running them in Windows
PowerShell.

To give an agent session the runbooks, make the skill folder
`.agents/skills/operator/` visible to it: sessions started in this repository
find it through `AGENTS.md`; for other working directories, copy or link the
folder into the CLI's personal skills folder (for Claude Code
`~/.claude/skills/operator/`, for Codex `~/.codex/skills/operator/`).

## Set up the token (Owner)

Credentials are read from `--token-file <path>`, `STUDIO_OP_TOKEN` (or the
compatible `AGENT_STUDIO_API_TOKEN`), a config `tokenFile`, or the existing
default credential file, in that order. A token value is never accepted as a
command-line argument. The board commands do not copy or persist credentials,
and all output redacts the loaded token, including a server response that echoes it.
File credentials retain the owner-only permission and ownership checks.

**The token is the default path** (Owner decision 06.12.2026, AGT-4747). An
API token with role `operator` gives `studio-op` everything the role allows:
no operator agent, no terminal login, no standing grant. What an operation
asks of you before it runs is your confirmation level for it (see
[Confirmation levels](#confirmation-levels)); with the defaults, card work,
routing, green acceptance and archives run at once.

1. Create the credential in Studio, signed in as the Owner:
   - **API token** (default): **Settings > Access**, section **Service
     accounts and API tokens**, role `operator` (it binds the narrow
     `operator-agent` role, OA-D4), the projects to operate or all projects,
     expiry 30 days (the default, at most 365). Studio shows the secret once.
   - **Operator session** (optional, device-bound): `studio-op login`, see
     [Login](#login). It needs an operator agent in **Settings > Access >
     Operator agents** ([operator agent setup](operator-agent.md), step 1) and
     your confirmation of the terminal's code with a second factor. The same
     levels apply to it.
2. As the agent user, write the secret into the file, never into a shell
   argument or a variable:

   ```sh
   umask 077
   mkdir -p ~/.config/agent-studio
   cat > ~/.config/agent-studio/operator-token   # paste, press Enter, then Ctrl-D
   chmod 600 ~/.config/agent-studio/operator-token
   ```

   On Windows, create the empty file first and then restrict its ACL before
   pasting the secret into it. These commands apply to a new file.

   ```powershell
   $dir = Join-Path $env:USERPROFILE '.config\agent-studio'
   New-Item -ItemType Directory -Force $dir | Out-Null
   $file = Join-Path $dir 'operator-token'
   New-Item -ItemType File $file -ErrorAction Stop | Out-Null
   $sid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
   icacls $file /setowner "*${sid}"
   icacls $file /inheritance:r /grant:r "*${sid}:(F)"
   ```

   After both `icacls` commands succeed, save the token as UTF-8 in the file
   using a text editor that preserves the file ACL. For an operator session use
   `operator-session` as the file name.
3. Point `studio-op` at the installation in `~/.config/agent-studio/studio-op.json`:

   ```json
   { "url": "https://studio.example.test" }
   ```

   Add `"credential": "operator-session"` to read the session file instead of
   `operator-token`. Connection keys are `url`, `tokenFile`, `credential` and `clientId`; the
   file never holds a token value. `hardwareDeviceKeys` configures login hardware.
   Use `--config <path>` or `STUDIO_OP_CONFIG` to select another config file;
   a relative `tokenFile` resolves beside that config file. Without a `url`,
   `studio-op` uses the local stable backend `http://127.0.0.1:5031`.

   The config `url` is the origin a credential belongs to. A token file or
   token variable is sent only to that origin, and an `operator-session` only
   to the origin `studio-op login` recorded for it. `--url` and
   `STUDIO_OP_URL` may only repeat that origin (a different path on the same
   origin is fine); any other origin is refused with `origin-mismatch` before
   the first request. To move to another Studio, edit `url` in the config
   file, and run `studio-op login` again for an operator session. A setup that
   named a networked Studio only through `--url` or `STUDIO_OP_URL` now puts
   that URL into the config.
4. Check it:

   ```sh
   studio-op auth status
   ```

   It prints the file permissions, the token kind and id (never the secret), the
   identity check against Studio, the readable projects, the actor and role
   (`GET /api/operator/access`), which operations wait for you at `click` and
   at `second-factor`, the routes an operator credential never reaches, and
   what stays with the Owner.

Rotate by writing the new secret into the same file; revoke the old token in
Settings > Access. If a secret was exposed anywhere, revoke it at once.

### Confirmation levels

Your role decides what `studio-op` can do; your confirmation level for each
operation decides what Studio asks you first. Each catalogued operation has
one level, stored in Studio, not in code
([security overview](../security/overview.md#operator-access-by-token-role-and-confirmation-level-owner-decision-06122026)):

| Level | What happens |
|---|---|
| `free` | Runs at once and is audited. Defaults: create, edit, move, requeue, steer, archive, route or model, prompt append, accept with green evidence, review step models, gate rerun, host drain and resume, service restart, stage deploy with full gate evidence. |
| `click` | Waits until you approve it with a click in Studio. Defaults: accept override without green evidence, archive of a card with unintegrated delivery, production promote, host configuration and certificates. |
| `second-factor` | Waits until you approve it with your second factor. Defaults: secrets, keys, access, exposure, data deletion, history rewrite, gate bypass, host enrollment, grants, changing a level, deploy blocker override. |

A waiting request prints its confirmation link at once, as the first line on
stderr, and exits 12:

```text
Waiting for the Owner: card.accept-override at confirmation level click. Confirm at https://studio.example.test/#/workspace/settings/access?approval=apr_...
```

Add `--wait` to any command to keep it waiting: after your approval,
`studio-op` repeats the exact request with the approval and prints its
result; a rejection exits 4, a lapse after 15 minutes exits 12. Without
`--wait`, repeat the same command once you approved it; commands with an
`--approval` option (`routing apply`, `post-merge lift-stop`) redeem the id
directly. Every refusal that names a level also names the switch that
changes it: **Settings > Access > Confirmation levels**. Until that page
ships, change a level with
`PUT /api/auth/iam/operator-confirmation-levels/{operation}` from your
signed-in browser session after a step-up; a token can never change one.

### Refusals

`studio-op` refuses before any request leaves the machine, with exit code 3:

| Code | Meaning |
|---|---|
| `token-file-missing` | An HTTPS or non-loopback Studio and no token file, or the configured credential file does not exist. |
| `token-file-permissions` | On Unix, run `chmod 600`. On Windows, follow the `icacls` hint. Only the current user, SYSTEM, and Administrators may have allow entries granting read or write. |
| `token-file-owner` | The file must belong to the current user. On Windows, the refusal includes an `icacls /setowner` command. |
| `token-file-not-regular` | Use a regular file. |
| `token-file-empty`, `token-file-invalid` | The file is empty or holds more than one value. |
| `token-environment-refused` | An environment variable other than `STUDIO_OP_TOKEN` or `AGENT_STUDIO_API_TOKEN` holds a token-shaped value. |
| `token-argument-refused` | A `--token` option or a token-shaped argument was given. |
| `token-requires-https` | A token would travel over plain HTTP to a non-loopback host, or `login` would receive a session that way. Loopback is exactly `localhost`, `::1` and the IPv4 addresses 127.0.0.0/8; a DNS name such as `127.example.com` is not. |
| `origin-mismatch` | `--url` or `STUDIO_OP_URL` names another origin than the one the credential belongs to: the config `url` (default `http://127.0.0.1:5031`), or for an operator session the origin `login` recorded. Also when `login` is pointed at another origin than the config `url`. The message names both origins; change the origin only in the config file. |
| `device-key-permissions`, `device-key-owner`, `device-key-not-regular`, `device-key-invalid` | The `login` device key file is accessible to others, belongs to another user, is not a regular file, or holds no P-256 key. |

In `auth status --json`, `credential.ownerOnly` reports the file permissions
and `credential.ownedByUser` reports ownership, including on an ownership or
permissions refusal. On Windows, `credential.mode` is null and both checks
use the ACL. If the ACL cannot be read, the check results are null and
selecting that credential file fails with `token-file-permissions`.

A prompt, title or log text that contains a token-shaped value is refused with
`token-in-content` (exit 2). Every line `studio-op` writes, including Studio
answers it prints, passes through redaction of the loaded token, every
Studio-issued token shape (`api.`, `sat.`, `oas.` and the other prefixes) and
bearer header values.

## Commands

Every command accepts `--json`, `--url`, `--config`, `--token-file` and
`--wait` (wait for your decision on a `click` or `second-factor` request).
JSON commands emit one document. The continuous `watch --json` emits one JSON
object per event line (NDJSON). Progress and refusal reasons go to stderr.

### Board working set

These commands replace private board scripts. Their exit contract is **0** for
a completed operation, **3** for a missing card, and **4** for a refusal,
including attention conflicts, stale revisions and `accept-refused`.
Local usage errors return 2, credential setup errors 3, and an unreachable
Studio 10. Every refusal includes the complete server answer in JSON output
and its reason on stderr. Bulk writes stop at the first failure and report
`completed` items and `failedCard`; already successful writes remain applied.
`top` exits 1 with `top-not-applied` when its read-back does not show the
named cards at the head of Ready.

| Command | Behavior |
|---|---|
| `snap` | Counts every lane (Archive uses the paged endpoint's total), Progress with CLI, escalations with date and first reason line, Human Review with an `accept` verdict, gate slots and pending work per project, open batches. |
| `card KEY... [--project NAME]` | Lane, CLI, model, reasoning level, parked reason (an operator park from `studio-op park`, else a decision-lane park), review verdict and integration state. |
| `ready [--project NAME]` | Ready in the order the remote claim scan offers it, from [`GET /api/tasks/ready-queue`](../operator-api.md#ready-queue-order). Each line reads `POSITION KEY PROJECT MODEL LEVEL`. Within a project this is the dispatch order. Across projects the cards interleave by rank, so each project's head comes before any second card. This order is not the board list, which shows one project after the other. The claim skips cards that the asking runner cannot take, such as cards with an open dependency, and those cards keep their place. |
| `deps [LANE...]` | Edges of open cards and each predecessor's current lane, including archived predecessors; missing targets say `not-found`. |
| `continue KEY FILE [LEVEL] [CLI] [MODEL]` | Read the file and submit a round. Also accepts the existing `--prompt-file`, `--thinking`, `--cli` and `--model` options. Reports the actual server status: queued to Ready, started, or saved. |
| `move LANE KEY...` | Move cards sequentially. Lane names such as `ready` and full states such as `2-ready` work. The existing `move KEY LANE` spelling also works. Use `accept` for completion. |
| `top KEY... [--project NAME]` | Put the cards first in their project's Ready queue in the given order. Cards outside Ready first move there with individually fenced moves (`targetIndex: 0`). If the queue does not then start with the named cards, `top` sends the whole lane in the new order to `POST /api/tasks/reorder`, as a drag and drop on the board does. This places every card in that lane. `top` then reads the queue back. It prints each card's position and exits 1 with `top-not-applied`, naming the actual positions, unless the named cards lead their project's queue in the given order. Cards of different projects each lead their own project. The guarantee is the claim order, not the next start: the claim still skips a head card that cannot run yet, such as one waiting for a dependency. |
| `route CLI MODEL LEVEL KEY --host HOST --project PROJECT` | Preview a single atomic card route change for Owner confirmation. |
| `depends KEY [DEP...]` | Replace dependencies, preserving the other reference relations; no DEP clears the list. |
| `accept KEY...` | Apply the green-evidence check below, then request completion. An existing card with red or missing review evidence returns `accept-refused` and exits 4. `accept --batch FILE` takes no key; see [Override batches](#override-batches). |
| `accept-with-reason KEY "reason"` | Submit `operatorOverride: true` and the written reason to the completion route. The server decides authority and may refuse, including when Owner approval is required. |
| `create FILE` | Create the JSON array below in Backlog, resolve local ids to stable keys, set all dependencies, then promote and order each project's cards in Ready. A card's optional `summary` (at most 1,000 characters) is sent with its create. |
| `quota` | Per-subscription window used percent, reset time and reading status from `/api/operator/capacity` (also available as cached readings to project-scoped tokens). Missing readings stay unknown. |
| `queue [--project NAME]` | Ready in dispatch order with the reason each card is not claimed now. Reads `GET /api/tasks/ready-queue`, `GET /api/operator/coding-capacity` and [`GET /api/operator/claim-decisions`](../operator-api.md#claim-decisions) in parallel, three calls for the whole queue. Header lines read `project NAME: limit USED of LIMIT (KEYS); slots USED/TOTAL used, FREE free, N admissible; ready R, claimable C` and `runner NAME: FREE free of TOTAL (USED used, N admissible)`. Each card line reads `POSITION KEY MODEL LEVEL CLASS[@RUNNER]: REASON`, with `(xN)` for a refusal repeated N times and `[+N]` when more reasons apply (JSON lists all under `reasons`). Classes: `dependency`, `parked` (an operator park with who, when and why, or a decision-lane park), `pending-completion`, `earlier-run-leased`, `overlap`, `project-limit`, `capability` (host capability or model acceptance), `quota`, `refused` (another claim refusal code), `dispatch-rule`, `admission`, `slot`, `behind` (claimable, but enough claimable cards are ahead for the admissible slots) and `claimable` (no blocker; names the starvation watchdog's cause when one is recorded). The runner is named when the reason comes from a runner's claim refusal. A refusal recorded before the card entered Ready is ignored. On a Studio without the claim decision route the reasons come from capacity alone and a line says so. |
| `claims [--runner NAME] [--since 15m] [--card KEY] [--limit N]` | Recent claim decisions from [`GET /api/operator/claim-decisions`](../operator-api.md#claim-decisions), oldest first: `TIME RUNNER KIND KEY [xN since TIME] CODE: REASON` for `claimed`, `rejected` and `lease-refused`, and `TIME fleet starvation waiting=N availableSlots=N: KEY: CAUSE; ...` for watchdog summaries. `--since` takes `90s`, `15m`, `2h` or bare minutes; the server keeps 60 minutes. `--runner` matches the runner name or id and keeps fleet summaries. |
| `why [KEY] [--project NAME]` | With a key, for a Ready card: show every published dependency, dispatch-rule and quota blocker plus exhausted project coding slots. Uses `/api/operator/coding-capacity`; no blocker is reported as an unexplained wait, not a promise to dispatch. For a card in Auto Review, show the latest review host placement from `reviewPlacements` of `/api/runner/auto-review-queue` (class `review-host`, with the reason code, coding host and detail) and the oldest pending attempt's unclaimable reason when it is this card. Without a key: the same output as `queue`. |
| `watch [--interval SECONDS] [--timeout SECONDS]` | Continuously poll board and batch snapshots for lane changes, new escalations and newly red batch or member gates. The default interval is 2 seconds. Ctrl-C or timeout releases the watcher lease and local lock and exits 0. |
| `get PATH`, `post PATH JSON`, `put PATH JSON` | Call an API path on the configured Studio origin. Card writes automatically acquire attention using the same query and send `If-Match`. Authorization remains the server's responsibility. |

Card commands that take `--project` use the Studio project display name to
disambiguate a key. Bulk `create` uses display names from `/api/watch-paths`
and its resolved storage path, never the repository path. Input `id` values
are local labels and are not sent as storage slugs. If omitted, the local id
is the card's one-based position as a string. An optional `summary` string of
at most 1,000 characters becomes the card's short summary; a longer or
non-string value is refused before any mutation.

`create` validates duplicate ids, unknown local dependencies and cycles before
any mutation. It is not a transaction: on failure it prints every `created`
key and a recovery note. Inspect those keys before retrying, since retrying
the whole file would create duplicates. All dependency writes finish before
the first promotion to Ready. File order is preserved within each project.

### Three worked examples

**1. Diagnose a stalled Ready queue.** Select a connection file holding
`{"url":"https://studio.example.test","tokenFile":"operator-token"}` with
the owner-only token file beside it:

```sh
export STUDIO_OP_CONFIG="$HOME/.config/agent-studio/connection.json"
studio-op snap
studio-op queue
studio-op claims --runner kori-coding --since 15m
studio-op why AGT-4100
studio-op deps ready
```

`queue` gives one reason per Ready card in dispatch order; `claims` shows what
the server decided for that runner, such as a head card refused every 7
seconds with `completion-pending` while cards behind it wait. A `dependency` reason names the predecessor. A `dispatch-rule` reason retains
the API's distinction between a current rejection and a last observed claim
refusal. A `quota` reason names the wait; `slot` means the project's published
coding pool has no free slot. Read `card` for the predecessor before acting.

For a card in Auto Review, `why` prints the review host placement, for
example:

```text
AGT-4100 review-host: review-host-other-hosts-loaded: Every other review host with a free slot is above its load target; coding host 'kori' reviews it. runner-01: load gate closed at 3.4 per core (threshold 1.5), load 40.8 on 12 cores.
```

`different-review-host-preferred` means the review waits up to five minutes
for the named idle host; `different-review-host-required` means the project
requires host separation. See
[Review host placement](../../system/domains/review.md#review-host-placement-d19-a-agt-3069).

**2. Create an ordered pair with a dependency.** Save this as `cards.json`:

```json
[
  {
    "id": "parser", "title": "Add the parser", "project": "Demo App",
    "mode": "coding", "type": "feature", "level": "high",
    "cli": "codex", "model": "<model from your Studio catalogue>",
    "prompt": "Implement the parser and verify its public input contract.",
    "summary": "Adds the input parser."
  },
  {
    "id": "consumer", "title": "Use the parser", "project": "Demo App",
    "mode": "coding", "type": "feature", "level": "high",
    "cli": "codex", "model": "<model from your Studio catalogue>",
    "prompt": "Wire the parser into the consumer and verify the integration.",
    "dependsOn": ["parser"]
  }
]
```

Replace the model placeholders with installed catalogue values, then run:

```sh
studio-op create cards.json --json
studio-op ready
studio-op deps ready
```

The response maps `parser` and `consumer` to their generated stable keys.
The second card's dependency is stored before either card reaches Ready.

**3. Send a review follow-up and monitor it.** Put the requested change in
`follow-up.md`, then queue it and inspect its eventual acceptance:

```sh
studio-op continue AGT-4100 follow-up.md high codex '<installed model>'
studio-op top AGT-4100 AGT-4101
studio-op watch --json --interval 2 --timeout 60
studio-op card AGT-4100
studio-op accept AGT-4100
```

If the card exists and its review evidence is red or missing, `accept` prints
the reason to stderr and exits 4. A missing card returns exit 3.

### Current API limits

There is no queue-only option on `continue`: Studio can start a round
immediately, queue it in Ready, or save it when promotion fails. The CLI
reports that outcome and does not interrupt a started run to simulate queuing.
Continuous `watch` observes transitions present at a poll. Each invocation
takes its first snapshot as an in-memory baseline, so short-lived states
between polls can be missed. Use [`watch --decisions`](#decision-watcher) to
resume from a saved cursor and exit on the next actionable decision-stream
event.
`why` and `queue` read published capacity, not an atomic dispatch permit or an
exhaustive scheduler trace. `ready`, `top` and `queue` use
`GET /api/tasks/ready-queue`; `queue` and `claims` use
`GET /api/operator/claim-decisions`, an in-memory record of the last 60 minutes
that a restart empties.

The existing advanced operator commands remain available:


| Command | Routes | Notes |
|---|---|---|
| `login [--agent <name>] [--label <text>] [--class <id>]... [--lifetime <value>] [--no-qr]` | `POST /api/auth/operator-sign-in`, `POST /api/auth/operator-sign-in/poll` | See [Login](#login). Sends no credential. |
| `auth status` | `GET /api/operator/decisions?limit=1`, `GET /api/watch-paths`, `GET /api/operator/access`, `GET /api/auth/operator-session/status` for an operator session | Local file checks, identity probe, actor and role, the operations at `click` and `second-factor` (`asksOwner` in `--json`), chosen end, idle end and binding kind. |
| `watch --decisions [--session <label>] [--after <cursor>\|--from-start] [--take-over --reason <text>] [--timeout <s>]` | `POST/DELETE /api/operator/watcher/lease`, `.../heartbeat`, `GET /api/operator/decisions/stream` | See [Decision watcher](#decision-watcher). |
| `triage [--project <p>]` | `GET /api/operator/batch-triage` | Flights, red and isolating members, pending pushes with age, next safe member operation. |
| `eject <card> [--project <p>]` | `POST /api/projects/{p}/batch-gate/members/{card}/eject` | The only member action during isolation. |
| `continue <card> --prompt-file <f> [--mode continue\|steer\|extend] [--reason] [--base-ref] [--model] [--cli] [--thinking]` | `POST /api/tasks/{card}/attention`, `POST /api/tasks/{card}/continue` | Studio starts from the card's latest result ref and returns it as `base`. |
| `move <card> <lane> [--run-intent revoke\|steer] [--reason <text>]` | `.../attention`, `POST /api/tasks/{card}/move` | Refuses the accepted lanes with `use-accept`. A move to `7-archive` (or `archive`) needs `--reason`; see [Archive](#archive). |
| `accept <card> [--reason <text>]` | `GET /api/tasks/{card}`, `GET .../review-projection`, `.../attention`, `.../move`, `POST /api/operator/log` | See [Accept](#accept). |
| `archive <card>... --reason <text>` | `.../attention`, `POST /api/tasks/{card}/move` per card | See [Archive](#archive). |
| `archive --batch <items.json> [--source <text>] [--project <p>] [--no-wait]` | `POST` and `GET /api/auth/operator-session/batches` | Protected cards only, for the Owner's confirmation; needs an elevated operator session with `cards.archive-override`. `accept --batch` works the same way for `cards.accept-override`. |
| `create --project <p> --title <t> [--ready] [--prompt-file <f>] [--type] [--cli] [--summary <text>]` | `GET /api/watch-paths`, `POST /api/tasks/` | `--ready` creates in `2-ready`, otherwise `0-backlog`. `--summary` sets the short summary (at most 1,000 characters). |
| `title <card> <title>` | `.../attention`, `PUT /api/tasks/{card}/title` | |
| `attempts <card> [--project <p>]` | `GET /api/attempts/tasks/{card}`; for a legacy card without attempts under its key, the same route with its task key or id | Current (`*`) and earlier run and review attempts: state, outcome, runner, start, lease expiry, pending completion and since when, result branch, terminal reason. See [Single-card operations](#single-card-operations). Needs `workspace.operate`. |
| `park <card> --reason <text> [--stop]` | `GET /api/attempts/tasks/{card}`, `.../attention`, `POST /api/tasks/{card}/park`; with `--stop` and a live run first `POST /api/tasks/{card}/stop` | Holds the card out of dispatch in its lane. `run-live` (6) with a live run and no `--stop`. Operation `card.requeue`. |
| `unpark <card>` | `.../attention`, `POST /api/tasks/{card}/unpark` | Returns the card to dispatch; says so when it was not parked. Operation `card.requeue`. |
| `brief <card> [--file <f>]` | `GET /api/tasks/{card}`; with `--file` also `GET /api/attempts/tasks/{card}`, `.../attention`, `PUT /api/tasks/{card}/files/prompt.md` | Prints the brief; `--file` replaces it (up to 256 KB) and prints a short diff. `run-live` (6) while a run is live. |
| `delete <card> --yes [--reason <text>]` | `GET /api/tasks/{card}`, `GET /api/attempts/tasks/{card}`, `.../attention`, `DELETE /api/tasks/{card}` | Drafts that never started only. `data.delete`, `second-factor` by default: prints the confirmation link and exits 12; with `--wait` it waits for the Owner and repeats the request. |
| `summary <card> <text>` | `.../attention`, `PUT /api/tasks/{card}/summary` | The short summary, at most 1,000 characters; Studio refuses it while a run is live (`task-running`, 6). |
| `capacity` | `GET /api/operator/capacity` | |
| `backups` | `GET /api/operator/backups` | Installation backup state and warnings (AGT-3574); the off-host target and key fingerprints are shown only with installation-wide operate permission, and host paths in error text read `<path>` without it (AGT-3737). |
| `security [--soon]` | `GET /api/security/posture` | Read only. The installation security view ranked by severity; `--soon` lists only what needs action within 14 days, in the text and the `--json` findings (`soonOnly: true`; the summary keeps the installation-wide counts). Needs `security.posture.read`, which the `operator-agent` role holds. |
| `routing` | `GET /api/model-selection/policy`, `GET /api/operator/capacity` | Central model selection policy and pins. |
| `routing set-step --step <id> --cli <cli> --host <runner> --project <p>` | `POST /api/projects/{p}/operator-admission/route-change/requests` | Preview one review aspect change. |
| `routing apply <request> --project <p> [--approval <id>]` | `POST /api/projects/{p}/operator-admission/route-change/requests/{id}/apply` | `project.route-request.apply`, `free` by default: applies at once. At `click` or `second-factor` it prints the confirmation link and exits 12. |
| `post-merge lift-stop --project <p> --reason <text> [--run <id>] [--approval <id>]` | `POST /api/projects/{p}/develop-check/lift-environment-stop` | `post-merge.stop-lift` (level at least `click`): without `--approval` it prints the confirmation link and exits 12; repeat the same command with `--approval`, or run it with `--wait`. See [develop stop from an environment fault](../develop-stop-environment-fault.md). |
| `post-merge run-again --project <p> --reason <text>` | `POST /api/projects/{p}/develop-check/fresh-run` | `gate.rerun` (T1): one fresh post-merge run of the current develop tip, even when it has a receipt. |
| `preflight restart\|deploy` | `GET /api/operator/preflight/{operation}` | Exit 8 with the named blockers. |
| `deploy plan --target-version <v> [--window <minutes>]` | `POST /api/operator/deploy/plan` | Ordered, expiring plan: drain, Task Server, readiness, Engine, hosts. |
| `hosts` | `GET /api/clients`, `GET /api/operator/coding-capacity`, [`GET /api/operator/hosts`](../operator-api.md#runner-hosts) | Every runner identity in one block; see [Runner hosts](#runner-hosts). |
| `host drain <runner>` | `GET /api/clients`, `POST /api/clients/{id}/drain` | `host.drain` (T1): the runner identity claims no new run or review; running work finishes. |
| `host status <runner>` | `GET /api/clients`, `GET /api/clients/{id}/drain-status` | `draining`, `drained` and the leased attempts it still runs. |
| `host resume <runner>` | `GET /api/clients`, `POST /api/clients/{id}/resume` | `host.resume` (T1): lifts the drain. A drain that ends in retirement stays. |
| `host set <runner> --load-threshold <x>\|default` | `GET /api/clients`, `PUT /api/clients/{id}/runner-capacity` | The central claim load threshold; see [Runner hosts](#runner-hosts). Needs `workspace.settings.write`, the permission of the slots. |
| `host reprobe <runner> (--capability <key> \| --cli <name>)` | `GET /api/clients`, `POST /api/clients/{id}/capabilities/reprobe` | `host.inspect` (T0): the runner re-probes one capability on its next claim answer. `--cli claude` means `provider-auth:claude`. |
| `log [--project <p>] [--after <cursor>]` | `GET /api/operator/log` | |
| `log append --project <p> --kind observed\|decided\|did\|handoff (--text <t> \| --text-file <f>) [--card <key>]... [--audit <id>]...` | `POST /api/operator/log` | |
| `magazine publish <file.md> [--scope <scope>] [--slug <slug>] [--persona <name>]` | `GET` and `PUT /api/magazine/{scope}/{slug}` | See [Magazine](#magazine). Needs `magazine.write`, which the `operator-agent` role holds. |

### Runner hosts

`studio-op hosts` (AGT-4781) prints one block per runner identity: enrolled
runner ids and identities a runner daemon reported from. People, retired
identities and unreadable identity files are left out.

```text
kori-coding runner_1f023d42aa18406fa6e6053976f07617 coding, admitting, heartbeat 2026-12-06T23:59:40Z (20 s ago)
  slots      1 used of 8 configured (bootstrap 4, adopted 8)
  load gate  open since 2026-12-06T08:00:00Z: 0.84 per core, threshold 2.00 (central)
  accepts    claude/claude-opus-5-5 unavailable, probed 19 min ago: The provider refused this model for the host login.
             claude/claude-sonnet-5-5 ready, probed 3 min ago
```

- The first line holds the name, id, kind (`coding`, `review`, `gate`,
  `integration` or `post`), mode (`admitting`, `drained since`, `retiring`) and
  the last heartbeat of the current instance.
- `slots` comes from the coding capacity read for coding runners: used and
  configured slots, the bootstrap value (`RUNNER_MAX_PARALLELISM`) and the
  adopted ceiling. A review runner shows its active slots and its role ceiling.
- `load gate` is what the runner reported in its last heartbeat: open or
  closed, since when, load per core and the threshold with its source, either
  `central` (the runner record) or `bootstrap` (the host's
  `RUNNER_CLAIM_MAX_LOAD_PER_CORE`). `central X not adopted yet` means the
  runner has not reported the new value yet. A runner that reports no gate
  shows its load per core and the central threshold.
- `accepts` lists model acceptance per CLI and model, as the runner last
  advertised it, with the age of the probe. `unavailable` includes a provider
  refusal that Studio holds for the host login. Models not probed yet for the
  current login fold into one line per CLI, such as
  `claude: 3 models not probed yet (...)`; `--json` lists each one.

`--json` returns the same facts under `runners[]` with `slots`, `loadGate`,
`threshold` (`central`, `reported`, `pending`) and `acceptance[]`, plus
`sources` naming the reads that answered. On a Studio without
`/api/operator/hosts`, the blocks show identities and slots and a closing line
names what is missing.

`studio-op host set NAME --load-threshold X` stores the claim load threshold
(load per core, 0.1 to 100) on the runner record. The running daemon adopts it
without a restart: a coding runner on its next claim poll, every runner on its
next capability advertisement (at most a minute). The daemon logs
`claim-load-gate threshold=X previous=Y source=central; applied without a restart`,
and the next `claim-load-gate closed` line names the new threshold.
`--load-threshold default` removes the central value; the runner returns to
its bootstrap `RUNNER_CLAIM_MAX_LOAD_PER_CORE`. The threshold has the authority
of the slots: the write needs `workspace.settings.write`. An `operator-agent`
session does not hold it, so `host set` exits 4 there and the Owner sets the
value.

Every `host` command takes the runner name or its id. A name that two live
identities share is refused with both ids (exit 2); an unknown name exits 5.
On a Studio whose identity list is not readable, the argument is used as the
id.

For a networked installation, use the
[networked deploy procedure](networked-deploy.md#prepare-and-approve-one-plan)
to attach the exact operator request and record the installation operator's
approval. The same procedure describes the fenced failed-switch rollback.

Card writes (`continue`, `move`, `accept`, `title`) first take or renew the
card's attention lease and send its revision as `If-Match`, as the
[attention contract](../operator-api.md#operator-log-and-card-attention)
requires for operator tokens. A 409 `attention-held` or 412
`stale-card-revision` means another actor works on the card.

### Login

`studio-op login` signs this terminal in as an operator agent (Dossier
[elevated operator session](../../operator-elevated-session/index.html), ES-3).

Prerequisite: **an operator agent exists.** Create it in **Settings > Access >
Operator agents** ([operator agent setup](operator-agent.md), step 1). While no
active operator agent exists, the confirmation page says so and offers that
page instead of a Confirm button. Run the full command with the agent's name or
id, and add `--class cards.archive-override` or `--class cards.accept-override`
when the session must archive or accept a card with an override:

```sh
studio-op login --agent "<name>" --class cards.archive-override --class cards.accept-override
```

Without `--agent`, login prints one line before the code that names this
prerequisite and the `--agent` form. The start route is anonymous, so Studio
does not tell the terminal whether an operator agent exists; the line appears
on every login without `--agent`.

It:

1. starts a resident `studio-op agent` under the same OS user and generates
   a fresh EC P-256 session key in memory, removing the retired ES-3 disk key;
2. starts a sign-in with the public key, the device label (`--label`, default
   `<OS user>@<machine>`), the agent (`--agent`, its name or id) and the
   requested action classes (`--class`, repeatable), without any credential;
3. prints the code, the confirmation link and a QR code of the link to stderr
   (`--no-qr` leaves the QR code out), so `--json` keeps stdout parseable;
4. polls with a fresh DPoP proof at the interval Studio names, slowing down when Studio answers
   `slow-down`, until the Owner confirms or denies or the code expires;
5. attaches the session to the signer, then writes `operator-session` through a
   private temporary file and a rename. The file has mode 600 on Unix and an
   owner-only ACL on Windows. The JSON `mode` field is null on Windows.
   Login sets `"credential": "operator-session"` in
   `studio-op.json` when it selects another file, and reports the actor, the
   delegating Owner, the chosen end and the classes. The token is never printed;
   every later line masks it.
6. records the Studio origin it signed in to in `operator-session-origin`
   beside the session file (`origin` in `--json`). Login signs in only to the
   config `url`; every later command sends the session only to the recorded
   origin. A session written before origins were recorded belongs to the
   config `url`.

A denied sign-in exits 13 (`sign-in-denied`), an expired code 14
(`sign-in-expired`). A denial, expiration or attachment refusal preserves the
existing session file. Login needs
HTTPS or a loopback address (`token-requires-https`, exit 3). ES-4 keeps the
private key only in resident memory. Commands and streams sign through a
mode-600 socket or, on Windows, a named pipe with a user-only ACL (Windows
PowerShell provides the transport). `operator-session-agent.json` stores only
public connection metadata. `studio-op agent` runs a foreground signer for
diagnostics. Login starts and manages its own resident automatically. If the
resident signer for the current token cannot provide a DPoP proof, the command
fails locally with `signer-unavailable`. Restart the signer or run
`studio-op login`. ES-5
certifies that session key with a persistent hardware device key before showing
the code, when a platform provider is available. Login reports `tpm`,
`secure-enclave` or a clear `memory` fallback, and `--json` reports the session's
`bindingKind`. See [platform setup](operator-agent.md#hardware-device-keys-es-5).

ES-6 adds `--lifetime 8h`, `24h`, `7d` or `30d`. This requests a shorter
preselection; it cannot increase the installation default. Studio offers only
lifetimes admitted by the role, agent and binding limits, with the Owner's
second factor confirming the choice. The resident renews its 60-minute session
key ten minutes before it ends, with a device signature and a proof from the
current key. Renewal and resident status checks do not count as idle activity.
A refusal names the reason and asks for `studio-op login`. No second factor is
needed for renewal. See the [lifetime and ending guide](operator-agent.md#choose-a-lifetime-and-renew-the-device-binding-es-6).

A copied session file gets 401 `dpop-required`. After the resident ends, sign
in again. It stops on failed login, expiry, a signed 401, or within five seconds
of detecting server revocation or a missing or replaced session file. A denied
second login keeps the earlier resident. Redirects are refused, and each
request, reconnect and stream uses a new proof. See the
[operator setup guide](operator-agent.md#3-start-a-session) and
[DPoP contract](../security/overview.md#proof-of-possession-binding-es-4).

### Decision watcher

`studio-op watch --decisions` reads the decision stream. The legacy
`--session`, `--after`, `--from-start` and `--take-over` options also select
this mode. It:

1. creates the local lock `~/.config/agent-studio/studio-op-watch.lock`
   (mode 600, holding the process id and lease id); a second watch on the same
   machine exits 9 with `scope: local-lock` without a request, and a lock left
   by a dead process is replaced;
2. takes the installation's watcher lease; a watcher on another machine gets
   409 `watcher-active` and exits 9 with `scope: server-lease`, the holder, its
   session label and its last heartbeat;
3. renews the lease at the heartbeat interval Studio returns, and exits 28 when
   the lease is lost;
4. reads the decision stream from the cursor saved by the previous watch in
   `studio-op-watch.cursor.json` (or `--after`, `--from-start`, or from now on
   the first run), reconnecting with the last cursor after an interruption;
5. prints the first actionable event and exits with its class code. A
   `watcher.heartbeat` event is not actionable. The lease and the lock are
   released on every exit.

`--take-over --reason <text>` replaces an active holder; Studio audits it in
the control plane audit before the lease changes.

### Accept

`studio-op accept` runs the OA-D5 check on the card and its fresh review
projection. For an existing card, `accept-refused` returns exit 4 and lists
every refusal reason. A missing card returns exit 3.

| Reason | When |
|---|---|
| `not-in-human-review` | The card is not in `5-human-review`. |
| `decision-card` | Decision cards stay with the Owner. |
| `decision-open` | A park for a human decision, an agent question or an unanswered steer (the blocker types the acceptance rail holds), an escalation, an `escalate` or `pending` orchestrator verdict, or an unanswered steer. |
| `evidence-missing` | No review attempt, or build and test evidence not proven. |
| `evidence-red` | The latest review is not `Pass`, build or tests failed, an aspect blocks, the delivery gate failed, or the verdict is reissue. |
| `evidence-disputed` | The latest local review reports concerns. |

When the evidence is green, the CLI requests a move to `6-completed`. Studio
enforces its completion checks, including integration proof. If Studio refuses
with `completion-content-gap`, the CLI reports `accept-refused` with reason
`evidence-missing` and exits 4. After a successful move, the CLI attempts to
append a `did` entry to the operator log recording the acceptance as the
operator agent's verdict. The card timeline names the token's own actor.

### Archive

Archiving is a routine operator operation (Owner decision 06.12.2026,
AGT-4743). `studio-op archive AGT-3116 AGT-3117 --reason "Never ran;
superseded by AGT-4724."` moves each named card to `7-archive` with the
reason, which Studio records on the card timeline and in the operator log.
The reason is one line of 8 to 500 characters; without it the command exits 2
with `archive-reason-required` before any request. `studio-op move <card>
7-archive --reason <text>` does the same for one card. Restore with a plain
move back, for example `studio-op move AGT-3116 0-backlog`.

The only exception is a card whose delivery is not in the integration branch:
archiving it discards work. Studio refuses that card with 409
`archive-needs-owner` and, for a Completed card, records the request on the
card (`ownerRequested: true` in the result). The Owner confirms it on the card
detail or from the attention view; nothing else is needed from the operator.
The command archives every other card, prints one line per card, and exits
with the code of the first refused card (6 for `archive-needs-owner`).
`--json` returns `results` with `card`, `archived`, `error`, `message` and
`ownerRequested` per card. An operator session needs a standing grant for the
T1 operation `card.archive`; see
[operator agent](operator-agent.md#overrides-accept-or-archive-a-card-with-a-written-reason).

`--batch <items.json>` is the protected path only; see
[Override batches](#override-batches). A batch item that needs no Owner says
so and names the routine command.

### Single-card operations

These commands replace raw API calls and Studio clicks for one card
(AGT-4782). They use the advanced exit codes: 2 for local input errors, 5 for
a missing card, 6 for the refusals below, 12 for an Owner confirmation.

- `studio-op attempts AGT-4745` reads the attempt authority. A line
  `Completion pending: run <id> since <time>` means the earlier run still owns
  its completion and the claim skips the card (AGT-4774); report it to the
  Owner if it lasts.
- `studio-op park AGT-4745 --reason "Hold until AGT-4774 lands"` takes the
  card out of dispatch without moving it and without touching an attempt. The
  reason is one line of 8 to 500 characters. With a live run the command
  refuses with `run-live`; `--stop` stops the run first and parks once it has
  ended (it waits about a minute). The stop route needs `project.runs.operate`
  and is not catalogued for an operator session, so a session asks the Owner
  to stop the run instead. `card` and `queue` show the reason as
  `parked`; the board shows the `operator-park` hold. The park stays across
  lane moves until `studio-op unpark AGT-4745`. Studio refuses a Completed or
  Archived card (`card-terminal`) and a card in run admission (`card-park-busy`).
- `studio-op brief AGT-4744` prints the brief. `--file brief.md` sends the
  file as the request body, so a large brief never becomes a shell argument.
  It is refused with `run-live` while a run is live: Studio refuses a local CLI
  run, and studio-op checks the attempt authority for a remote one.
- `studio-op delete AGT-4755 --yes` deletes only a draft that never started:
  it refuses a card with run attempts (`card-started`), and Studio refuses any
  other execution or delivery evidence (`card-delete-protected`). The output
  names the deleted key, title, lane and project. Retain started work with
  `archive`.
- `studio-op summary AGT-4782 "Adds operator park and brief commands."` sets
  the short summary; `create --summary` and the bulk `summary` field set it at
  creation.

### Override batches

An override batch asks the Owner to confirm card moves that the routine
commands refuse: `accept --batch` completes Human Review cards without green
evidence (class `cards.accept-override`), and `archive --batch` archives
Completed cards whose delivery is not integrated (class
`cards.archive-override`). Both submit typed items to
`POST /api/auth/operator-session/batches`, and Studio executes only the items
the Owner selects.

```sh
studio-op accept --batch items.json --source owner-chat
studio-op archive --batch items.json --source owner-chat --no-wait
```

Prerequisites:

1. **A live operator session.** Sign in with `studio-op login` and request the
   class: `--class cards.accept-override` for acceptances,
   `--class cards.archive-override` for archives (see [Login](#login)). An
   API token, or no live session, gets 401 `operator-session-required`. A
   session whose Owner confirmation does not include the class, or whose
   elevation ended, gets 403 `batch-class-required`.
2. **A role binding** that lets the operator agent change cards in each
   item's project. Without it Studio still records the batch but refuses
   that item and names the missing binding.

The file is a JSON array of 1 to 25 items, at most 64 KB, with no
token-shaped value. Each item has:

| Field | Required | Meaning |
|---|---|---|
| `card` | yes | The card key, for example `AGT-4744`. |
| `reason` | yes | Why this override is right. Studio records it on the card timeline. |
| `project` | no | The project name. Defaults to `--project`. |
| `reservation` | `accept` only | One line naming what the evidence does not prove. Studio shows the blocking review aspects instead when the review projection has any. |

```json
[
  { "card": "AGT-4744", "project": "Agent Studio",
    "reason": "Owner decision in chat: the delivery is integrated and every review command passed.",
    "reservation": "The review projection showed no attempt when the batch was written." }
]
```

`targetLane` is set by the command (`6-completed` or `7-archive`); a file
that names another lane is refused. Name the cards in the file only:
`accept --batch` ignores card keys on the command line, and
`archive --batch` refuses them.

`--source` states where the instruction came from. Studio keeps the trust
class (`owner-chat`, `card`, ... or `unstated`) and shows your text beside
it.

Studio checks each item at submission and shows the Owner the refusal beside
the item. For an acceptance the card must be in `5-human-review`, its
delivery integrated, and its review projection must list at least one
attempt ("The review has not run." otherwise). For an archive the card must
be in `6-completed` with a delivery that could be discarded.

The first line, written at once to stderr, is
`Batch <id>: Owner confirmation at <link>`. Give the Owner the link. The
Owner confirms or rejects the batch in Studio, from Needs you or through the
link (**Settings > Access**), selects the items to run and confirms once with
a passkey or authenticator step-up; see
[Confirm a batch in Needs you](operator-agent.md#confirm-a-batch-in-needs-you-es-8).
Never confirm on the Owner's behalf. A batch the Owner has not
decided within **30 minutes** lapses as `expired`; a batch whose session or
elevated class ends first is `cancelled`. A session holds at most 20
undecided batches (429 `approval-queue-full`). Before each move Studio checks
again that the card has not changed since submission and counts the item
against the class's hourly limit (30 acceptances, 10 archives).

Without `--no-wait` the command polls every 5 seconds until the batch leaves
`pending` and `executing`, then prints the batch state (`confirmed`,
`rejected`, `expired` or `cancelled`) and one line per item: `executed` or
`skipped` with its reason. `--no-wait` returns right after submitting; open
the link to follow the batch.

Exit codes. The command exits 0 once the batch reaches a final state,
whatever that state is, so read `state` and each item's `state` in `--json`.
A malformed file or item exits 2 (`batch-file-invalid`, `batch-size-invalid`,
`batch-item-invalid`, `batch-target-invalid`). Studio refusals follow each
command's contract: `accept --batch` is a board working-set command, so 404
exits 3 and every other refusal, including 401 `operator-session-required`
and 403 `batch-class-required`, exits 4. `archive --batch` uses the advanced
table in [Exit codes](#exit-codes): 401 exits 3, 403 exits 4, 409 exits 6.

### Magazine

`magazine publish` publishes or refreshes one magazine article
([magazine domain](../../system/domains/magazine.md)) from a Markdown file
with front matter:

```markdown
---
scope: project:PROJ-002
slug: decision-notes
title: "Decision notes: 10 November"
summary: 29 cards wait for you; 24 can be accepted, 4 need your decision, 1 gets rework.
kind: decision-brief
persona: Editor
sources:
  - card:AGT-3714
  - dossier:docs/dossiers/magazine.md
  - batch:batch-17
---

## Waiting for you
...
```

- Front matter keys: `scope` (`installation`, `workspace:<id>` or `project:<id>`),
  `slug`, `title`, `summary` (one paragraph; `summary: >` folds indented
  lines), `kind` (`digest`, `decision-brief`, `report`, `note`), `sources`
  (`card:`, `dossier:` or `batch:` entries, as a `-` list or `[a, b]`) and
  the optional `persona`.
- `--scope`, `--slug` and `--persona` override the front matter. An unknown
  key is a usage error (`front-matter-invalid`).
- The rest of the file is the Markdown body, at most 256 KiB
  (`magazine-body-too-large` before any request).
- The command reads the article first and then sends `PUT` with that revision
  as `If-Match`: one call creates the article or refreshes it.
- A writer that lands between the read and the write makes Studio answer
  409 `revision-conflict` (exit 6). Run the command again to publish on top
  of the newer revision.
- Studio sets the author from the token. The text output names the scope,
  slug and new revision; `--json` adds `created` and `previousRevision`.

### Routing

The Dossier routes review model changes through central model selection
(AGT-3459). The central consumer policy (`PUT
/api/model-selection/policy/consumers/{consumer}`) is an installation-wide
setting and stays with the Owner. For one future review aspect, use
`studio-op routing set-step --step <id> --cli <cli> --model <model> --thinking <level> --host <runner> --project <project>`.
For an unclaimed card, use
`studio-op route <cli> <model> <level> <card> --host <runner> --project <project>`.

Run `studio-op routing apply <request> --project <project>` with your token or
session. `project.route-request.apply` is `free` by default, so the route
applies at once. If you set it to `click` or `second-factor`, the command
prints the confirmation link and exits 12; after your approval repeat it with
`--approval <approval-id>`, or run it with `--wait`. Each review request admits one canary on the
selected runner. Review its evidence with
`studio-op routing receipt <request> --project <project> --attempt <review-attempt>`.
If the receipt records matching observed usage, use
`studio-op routing extend <request> --project <project> --attempt <review-attempt>`
to request a separate confirmation for future plans. To restore the saved
route, use `studio-op routing undo <request> --project <project>` and confirm
that operation separately.

## Exit codes

The board working set above uses 0 for success, 3 for a missing card or
an HTTP 404, and 4 for other API refusals and `accept-refused`. Continuous
`watch` returns 0 on Ctrl-C or timeout and 9 on a local watcher lock conflict.
The advanced commands and `watch --decisions` use the following codes. The
watcher entries in this table apply to decision mode.

| Code | Meaning |
|---:|---|
| 0 | Done. `watch` with `--timeout`: no event in time. |
| 1 | Failure (Studio 5xx or an unexpected error). |
| 2 | Usage error, invalid input, `use-accept`, `archive-reason-required`, `token-in-content`; Studio 400. |
| 3 | Credential refusal (table above) or Studio 401. |
| 4 | Forbidden (Studio 403). |
| 5 | Not found (Studio 404). |
| 6 | Conflict: Studio 409, 412 or 428 without a more specific code. |
| 8 | `preflight-blocked`: the restart or deploy preflight names blockers. |
| 9 | `watcher-active`: another watcher holds the lock or lease. |
| 10 | `studio-unreachable`. |
| 11 | `batch-isolation-active`: the card is a member of a batch under isolation. |
| 12 | `approval-required`: an operation at level `click` or `second-factor` waits for the Owner; the first stderr line is its confirmation link. Also a lapsed or cancelled approval under `--wait`. |
| 13 | `sign-in-denied`: the Owner denied the `login`, or its session ended before collection. |
| 14 | `sign-in-expired`: the `login` code expired or was already used. |
| 20 | Watch woke on `escalation.opened`. |
| 21 | Watch woke on `human-review.ready`. |
| 22 | Watch woke on `decision-card.opened`. |
| 23 | Watch woke on `backend.stalled`, `progress.idle-with-ready` or `gate-host.unreachable`. |
| 24 | Watch woke on `batch.red`, `batch.isolating` or `batch.record-unreadable`. |
| 25 | Watch woke on `push.pending-overdue` or `push.blocked`. |
| 26 | Watch woke on `quota.exhausted` or `quota.fallback-active`. |
| 27 | Watch woke on `stream.gap`: events were lost; read triage and capacity. |
| 28 | The watcher lease was lost (taken over). |
| 29 | Watch woke on an event type this release does not know. |
| 130 | Watch was interrupted (SIGINT or SIGTERM). |

Use the board command contract above when replacing a private script; use
this advanced table for decision-watcher runbooks and the other commands.

## Not included

`studio-op` has no Git command, no SSH, and no host execution: a deploy plan is
printed, and its host steps run as typed host operations the Owner granted. An
MCP server is out of scope; one may wrap this CLI later.

## Verification

Run `node tools/studio-op/tools-contract.mjs` from the repository root, or
`npm --prefix frontend run tools-contract`. The named check runs the declared
file list serially with a 60-second per-test timeout and checks the reported
platform skips. The broader
`node --test tools/studio-op/test/*.test.mjs` command also runs the routing drill.

For a Windows 11 check after integration, run these from the repository root in
Windows PowerShell 5.1 with the Node version from `.nvmrc`.

```powershell
npm.cmd ci --prefix frontend
node tools/studio-op/tools-contract.mjs
node --test tools/studio-op/test/*.test.mjs
```

The end-to-end spec `frontend/e2e/operator/studio-op-operator-cli.spec.ts` runs
every working-set operation against the prebuilt networked stack in its own
`operator-cli` profile: `npm --prefix frontend run e2e -- e2e/operator/studio-op-operator-cli.spec.ts`.
