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

`studio-op` is a Node script with no dependencies beyond Node 22 or newer, the
repository toolchain (`.nvmrc`). It lives in `tools/studio-op/`. This page is
the one place for its usage; `tools/studio-op/README.md` only points here.

Install it for the OS user that runs the operator agent (see
[operator agent setup](operator-agent.md), step 2: its own user, without your
SSH keys):

```sh
# From a checkout of this repository, as the agent user:
npm install --global ./tools/studio-op
studio-op --version
```

Without a global install, run `node tools/studio-op/studio-op.mjs` in
place of `studio-op`. `studio-op --version` prints the version.

To give an agent session the runbooks, make the skill folders
`.agents/skills/operator/` and `.agents/skills/operator-*/` visible to it: the
core `operator` package names the package for each command and runbook.
Sessions started in this repository find them through `AGENTS.md`; for other
working directories, copy or link each folder into the CLI's personal skills
folder (for Claude Code `~/.claude/skills/<folder>/`, for Codex
`~/.codex/skills/<folder>/`).

### Windows workstation

This setup worked for the Owner's operator session on Windows 11 on
06.12.2026. The CLI uses `powershell.exe` (Windows PowerShell 5.1) for file ACL
checks and the resident signer pipe.

1. Install Node 22 or newer.
2. Check out only what the operator workstation needs. A full checkout of the
   repository failed on Windows because of paths removed in AGT-4732; a sparse
   checkout of the CLI, the operator skill packages and the operations docs works:

   ```powershell
   git clone --filter=blob:none --no-checkout <repository url> agent-studio
   cd agent-studio
   git sparse-checkout set tools/studio-op .agents/skills/operator .agents/skills/operator-guardrails .agents/skills/operator-cards .agents/skills/operator-routine .agents/skills/operator-deploy .agents/skills/operator-batch-gate .agents/skills/operator-ready-queue docs/operations
   git checkout <branch>
   ```

3. Install the CLI from the checkout. `npm install --global <folder>` creates a
   link, so a `git pull` of the checkout updates the CLI:

   ```powershell
   npm.cmd install --global .\tools\studio-op
   studio-op.cmd --version
   ```

4. Write `%USERPROFILE%\.config\agent-studio\studio-op.json` with the
   Studio origin, the token file and a client id, for example
   `{ "url": "https://studio.example.test", "tokenFile": "operator-token", "clientId": "owner-workstation" }`.
   Create the token file as in [Set up the token](#set-up-the-token-owner).
5. Make the operator skill visible to Claude Code and Codex with a directory
   junction, so it follows the checkout as well (in `cmd.exe`):

   ```bat
   mklink /J "%USERPROFILE%\.claude\skills\operator" "<checkout>\.agents\skills\operator"
   mklink /J "%USERPROFILE%\.codex\skills\operator" "<checkout>\.agents\skills\operator"
   ```

Use `studio-op.cmd` for the examples below when running them in Windows
PowerShell.

**Git Bash rewrites API paths.** In Git Bash (MSYS), an argument that starts
with `/` is converted to a Windows path before Node sees it:
`studio-op get /api/clients` arrives as `C:/Program Files/Git/api/clients`.
A path that contains `?` escapes the conversion. `studio-op` handles both
forms:

- Write the API path without its leading slash; Git Bash leaves it alone:

  ```sh
  studio-op get api/clients
  ```

- A path that starts with a drive letter is always a converted one. When it
  holds an `api` segment, `studio-op` restores the API path from that segment
  (`C:/Program Files/Git/api/clients` becomes `/api/clients`, the query is
  kept) and says so on stderr. A converted path without an `api` segment fails
  with `invalid-path` (exit 2), and the message names Git Bash and
  `MSYS_NO_PATHCONV=1`.
- To switch the conversion off for one command:

  ```sh
  MSYS_NO_PATHCONV=1 studio-op get /api/clients
  ```

Windows PowerShell and `cmd.exe` do not convert paths.

## Set up the token (Owner)

Credentials are read from `--token-file <path>`, `STUDIO_OP_TOKEN` (or the
compatible `AGENT_STUDIO_API_TOKEN`), a config `tokenFile`, or the file the
config `credential` names (`operator-token` by default, or
`operator-session`), in that order: the first one present wins. `auth status`
names the credential in use. A token value is never accepted as a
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
   - **API token** (default): **Settings > Access**, section **API tokens**,
     **New API token**, role `operator` (it binds the narrow
     `operator-agent` role, OA-D4), the projects to operate or all projects,
     expiry 30 days (the default; 7, 90 or 365 days). Studio shows the secret
     once, together with a ready-to-copy setup line for step 2 and 3:
     `umask 077 && mkdir -p ~/.config/agent-studio && printf '%s\n' '{"url":"<this Studio>","tokenFile":"operator-token"}' > ~/.config/agent-studio/studio-op.json && cat > ~/.config/agent-studio/operator-token`.
     Run it as the agent user, paste the token, press Enter, then Ctrl-D. It
     replaces an existing `studio-op.json`; the token never appears in an
     argument or the shell history.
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
   `operator-token`; a `tokenFile` in the same file outranks it, so remove that
   key (`studio-op login` does both). Connection keys are `url`, `tokenFile`, `credential` and `clientId`; the
   file never holds a token value. `hardwareDeviceKeys` configures login hardware.
   Use `--config <path>` or `STUDIO_OP_CONFIG` to select another config file;
   a relative `tokenFile` resolves beside that config file. Without a `url`,
   `studio-op` uses the local stable backend on IPv4 loopback, port 5031.

   **Installation profiles** (AGT-5031): a config with a `profile` key (for
   example `agt-dev` or `agt-prod`, lowercase letters, digits and hyphens) is
   one explicit installation profile. It must name its own `url` (HTTPS; a
   loopback address is allowed for tests), `clientId` (not `local-default`) and
   `tokenFile` or `credential`; otherwise it is refused with `config-invalid`.
   It refuses `STUDIO_OP_TOKEN`, `AGENT_STUDIO_API_TOKEN`, `STUDIO_OP_URL` and
   `--token-file` with `profile-ambient-override` (exit 3) before any request,
   so nothing in the environment can send another installation's token or
   reach another origin. `auth status` prints `Profile:` with the profile name,
   client id and config file, and `--json` returns them under `profile`
   (`name` is `null` without a profile). The AGT-DEV and AGT-PROD setup is in
   [Separate AGT-DEV and AGT-PROD identities](dev-prod-identities.md#3-two-studio-op-profiles-owner).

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
| `free` | Runs at once and is audited. Defaults: create, edit, move, requeue, steer, archive (unintegrated delivery included), route or model, prompt append, accept with green evidence, review step models, provider preference, gate rerun, host drain and resume, service restart, stage deploy with full gate evidence, Dossier create, publish, set and move (archiving a Dossier included). |
| `click` | Waits until you approve it with a click in Studio. Defaults: accept override without green evidence, production promote, host configuration and certificates. |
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
`--approval` option (`routing apply`, `post-merge lift-stop`, role changes)
redeem the id directly. Refusals that name a level point to **Settings >
Access > Confirmation levels**, where the Owner can save changes to
configurable levels with one second factor. Find pending approvals in
**Settings > Access > Waiting requests** and confirm or deny several at once
with one second factor.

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
| `token-requires-https` | A token would travel over plain HTTP to a non-loopback host, or `login` would receive a session that way. Loopback is exactly `localhost`, `::1` and the IPv4 loopback block (first octet 127); a DNS name such as `127.example.com` is not. |
| `origin-mismatch` | `--url` or `STUDIO_OP_URL` names another origin than the one the credential belongs to: the config `url` (by default the local stable backend on IPv4 loopback, port 5031), or for an operator session the origin `login` recorded. Also when `login` is pointed at another origin than the config `url`. The message names both origins; change the origin only in the config file. |
| `device-key-permissions`, `device-key-owner`, `device-key-not-regular`, `device-key-invalid` | The `login` device key file is accessible to others, belongs to another user, is not a regular file, or holds no P-256 key. |

In `auth status --json`, `credential.ownerOnly` reports the file permissions
and `credential.ownedByUser` reports ownership, including on an ownership or
permissions refusal. On Windows, `credential.mode` is null and both checks
use the ACL. If the ACL cannot be read, the check results are null and
selecting that credential file fails with `token-file-permissions`. If the
Windows ACL check reports an error, the message includes its first line and
the `icacls` command for inspecting the ACL.

A prompt, title or log text that contains a token-shaped value is refused with
`token-in-content` (exit 2). Every line `studio-op` writes, including Studio
answers it prints, passes through redaction of the loaded token, every
Studio-issued token shape (`api.`, `sat.`, `oas.` and the other prefixes) and
bearer header values.

## Commands

Every command accepts `--json`, `--url`, `--config`, `--token-file` and
`--wait` (wait for your decision on a `click` or `second-factor` request).
The global options may also stand before the command: `studio-op --json
accept AGT-1` is `studio-op accept AGT-1 --json`. Any other option before the
command is a usage error (`unknown-option`, exit 2); it never prints the help
text. With `--json`, every command writes exactly one JSON document to stdout,
on success and on failure; so do `--version`, the help and `<command> --help`.
Parse stdout with one `JSON.parse`. Progress, notes and refusal reasons go to
stderr as text, never as a second JSON document. The continuous `watch --json`
is the one stream: one JSON object per event line (NDJSON).

### Board working set

These commands replace private board scripts. They use the same
[exit codes](#exit-codes) as every other command: 0 for a completed
operation, 5 for a missing card, 6 for attention conflicts and stale
revisions, 7 for `accept-refused`, 15 when Studio answers 401. Before
AGT-4734 they exited 3 for a missing card and 4 for every refusal; a script
written for that must branch on the codes of the table. Every refusal
includes the complete server answer in JSON output and its reason on stderr. Bulk writes stop at the first failure and report
`completed` items and `failedCard`; already successful writes remain applied.
`top` exits 1 with `top-not-applied` when its read-back does not show the
named cards at the head of Ready.

| Command | Behavior |
|---|---|
| `snap [--timing]` | Counts every lane (Archive uses the paged endpoint's total), Progress with CLI, escalations with date and first reason line, Human Review with an `accept` verdict, gate slots and pending work per project, open batches. `--timing` writes one line per HTTP request to stderr as it finishes, with the method, API path and elapsed milliseconds. Timing is off by default and stdout keeps the same format, including with `--json`. |
| `card KEY... [--project NAME]` | Lane, CLI, model, reasoning level, parked reason (an operator park from `studio-op park`, else a decision-lane park), review verdict and integration state. A card marked to run alone shows `exclusive=<reason> (by <actor> at <time>)`; `--json` carries the mark as `exclusive` or `null`. Each card line ends with `link=<url>`. |
| `ready [--project NAME]` | Ready in the order the remote claim scan offers it, from [`GET /api/tasks/ready-queue`](../operator-api.md#ready-queue-order). Each line reads `POSITION KEY PROJECT MODEL LEVEL`. Within a project this is the dispatch order. Across projects the cards interleave by rank, so each project's head comes before any second card. This order is not the board list, which shows one project after the other. The claim skips cards that the asking runner cannot take, such as cards with an open dependency, and those cards keep their place. |
| `deps [LANE...]` | Edges of open cards and each predecessor's current lane, including archived predecessors; missing targets say `not-found`. |
| `continue KEY FILE [LEVEL] [CLI] [MODEL]` | Read the file and submit a round. Also accepts the existing `--prompt-file`, `--thinking`, `--cli` and `--model` options. Reports the actual server status: queued to Ready, started, or saved. |
| `move LANE KEY...` | Move cards sequentially. The CLI reads each card to resolve its link before requesting the move. Lane names such as `ready` and full states such as `2-ready` work. The existing `move KEY LANE` spelling also works. Use `accept` for completion. |
| `top KEY... [--project NAME] [--force]` | Put the cards first in each project's Ready queue in the given order. Before writing, check that each card is in Backlog or Ready and read its current run via `GET /api/attempts/tasks/{key}` (`workspace.operate`). A different lane, live run lease or pending completion exits 6 with `top-refused` and the reason. Backlog moves send `expectedSourceState: "0-backlog"` with `targetIndex: 0` so Studio refuses a concurrent lane change. `--force` uses the previous behavior, attempting to move cards from any lane subject to Studio's normal move rules. If the named cards do not yet lead the queue, `POST /api/tasks/reorder` updates the whole Ready order. Read-back prints each card's position and exits 1 with `top-not-applied` if the requested order is missing. Claims can skip a head card that is waiting for a dependency or otherwise ineligible. |
| `reoffer KEY... [--project NAME]` | Clear each recorded dispatch rejection with `DELETE /api/tasks/{key}/dispatch-rejection` (`project.runs.operate`). Take attention, read the card's `executionLocation.lastRejection`, then send the attention revision as `If-Match`. Print the cleared reason, or `no rejection` when the card shows none. If the same rejection remains visible after the write, exit 1 with `reoffer-not-applied`. The next dispatch tick can offer the card again and record a new refusal. |
| `route CLI MODEL LEVEL KEY... [--project NAME] [--pin-mode hard\|preference] [--dry-run] [--reason TEXT]` | Pin the route of each card that is not running with one `PUT /api/tasks/{key}/route` per card (attention and `If-Match` as for every card write). The pin mode defaults to `hard`. Studio refuses a running card with `card-running` (exit 6) and the card keeps the route its run started with; the other cards are still routed, every card is reported, and the first refusal decides the exit code. Studio records each change on the card timeline (`route_changed`, previous and new value); `route` appends one `did` entry per project to the operator log. `--dry-run` reads the cards and prints the change without writing it, marking cards in Progress as refused. `--dry-run --host HOST --project NAME` with one key previews a scoped route request instead, which `routing apply` redeems. |
| `prompt append KEY... --file SECTION.md [--project NAME]` | Append the section to the prompt of each card that is not running (`POST /api/tasks/{key}/prompt/append`). A card whose prompt already holds the section's first non-blank line as a line of its own is skipped (`appended: false`), so a rerun changes nothing. A running card is refused with `card-running` (exit 6). Studio records the brief change on the card timeline (`brief_changed`). An empty section exits 2 before any request; a section holds at most 64 KiB. |
| `reroute CLI MODEL LEVEL KEY... [--project NAME]` | Change the CLI, model and reasoning level of unclaimed cards (for example in Backlog or Ready) with two fenced writes per card: `PUT /api/tasks/{card}/cli-type`, then `PUT /api/tasks/{card}/model` with the level. Studio refuses a claimed card with 409. Unlike `route`, it sets no pin and writes no timeline or operator log entry of its own. |
| `depends KEY [DEP...]` | Replace dependencies, preserving the other reference relations; no DEP clears the list. |
| `accept KEY...` | Apply the green-evidence check below, then request completion. An existing card with red or missing review evidence returns `accept-refused` and exits 7. `accept --batch FILE` takes no key; see [Override batches](#override-batches). |
| `accept-with-reason KEY "reason"` | Submit `operatorOverride: true` and the written reason to the completion route. The server decides authority and may refuse, including when Owner approval is required. |
| `create FILE` | Create the JSON array below in Backlog, resolve local ids to stable keys, set all dependencies and relations, then promote and order each project's cards in Ready. Prints `localId -> KEY Ready` per card. A rerun of the same file reuses the cards an interrupted run left behind (see below). A card's optional `summary` (at most 1,000 characters) is sent with its create. |
| `quota` | Per-subscription window used percent, reset time and reading status from `/api/operator/capacity` (also available as cached readings to project-scoped tokens). Missing readings stay unknown. |
| `queue [--project NAME]` | Ready in dispatch order with the reason each card is not claimed now. Reads `GET /api/tasks/ready-queue`, `GET /api/operator/coding-capacity` and [`GET /api/operator/claim-decisions`](../operator-api.md#claim-decisions) in parallel, three calls for the whole queue. Header lines read `project NAME: limit USED of LIMIT (KEYS); slots USED/TOTAL used, FREE free, N admissible; ready R, claimable C` and `runner NAME: FREE free of TOTAL (USED used, N admissible)`. Each card line reads `POSITION KEY MODEL LEVEL CLASS[@RUNNER]: REASON`, with `(xN)` for a refusal repeated N times and `[+N]` when more reasons apply (JSON lists all under `reasons`). Classes: `dependency`, `parked` (an operator park with who, when and why, or a decision-lane park), `pending-completion`, `earlier-run-leased`, `overlap`, `project-limit`, `capability` (host capability or model acceptance), `quota`, `refused` (another claim refusal code), `dispatch-rule`, `admission`, `slot`, `behind` (claimable, but enough claimable cards are ahead for the admissible slots) and `claimable` (no blocker; names the starvation watchdog's cause when one is recorded). The runner is named when the reason comes from a runner's claim refusal. A refusal recorded before the card entered Ready is ignored. On a Studio without the claim decision route the reasons come from capacity alone and a line says so. |
| `claims [--runner NAME] [--since 15m] [--card KEY] [--limit N]` | Recent claim decisions from [`GET /api/operator/claim-decisions`](../operator-api.md#claim-decisions), oldest first: `TIME RUNNER KIND KEY [xN since TIME] CODE: REASON` for `claimed`, `rejected` and `lease-refused`, and `TIME fleet starvation waiting=N availableSlots=N: KEY: CAUSE; ...` for watchdog summaries. `--since` takes `90s`, `15m`, `2h` or bare minutes; the server keeps 60 minutes. `--runner` matches the runner name or id and keeps fleet summaries. |
| `why [KEY] [--project NAME]` | For a Ready card, show published dependency, dispatch-rule and quota blockers plus exhausted project coding slots from `/api/operator/coding-capacity`. Dependency waits come first, and a stale repository preflight proof without a failed probe comes last with `refreshes on the next claim`. For an Auto Review card, read `liveStatus.queue` from `GET /api/tasks/{key}` for the review runner and start time, the integration queue position or activity, and the last merge failure on one line when available. Reviews older than 60 minutes are flagged. An integration conflict hold shows the owner card’s link and current lane when Studio returns that card. The latest review host placement, a `host-start-memory` refusal and the oldest pending attempt's unclaimable reason come from `/api/runner/auto-review-queue`. Without a key, show the same output as `queue`. |
| `watch [--interval SECONDS] [--timeout SECONDS]` | Continuously poll board and batch snapshots for lane changes, new escalations and newly red batch or member gates. The default interval is 2 seconds. When Studio is unreachable, answers 5xx or answers 202 while its index warms, the watch reads again with backoff (from the interval up to 30 seconds) and keeps its last snapshot as the baseline. Ctrl-C (SIGINT), SIGTERM and `--timeout` release the watcher lease and local lock and exit 0. A lost watcher lease ends it with 28, as in [Decision watcher](#decision-watcher). |
| `get PATH`, `post PATH JSON`, `put PATH JSON` | Call an API path on the configured Studio origin. `PATH` may be written without its leading slash (`api/tasks/AGT-1`); a path Git Bash converted is restored or refused, see Git Bash above. `post` and `put` take the JSON body inline, from stdin with `-` (`studio-op put api/tasks/AGT-1/model - < body.json`) or from a file with `--body-file FILE` (`--body-file -` also reads stdin); a file or stdin body may hold up to 4 MB (`text-file-too-large` or `body-too-large` above that), so a large brief does not run into the Windows command-line limit of 32,767 characters. Give the body once: inline and `--body-file` together fail with `body-ambiguous`. The body must be valid JSON (`invalid-json`, exit 2) and must not hold a token-shaped value (`token-in-content`); nothing is sent otherwise. Card writes automatically acquire attention using the same query and send `If-Match`. Authorization remains the server's responsibility. |

Card links use the origin from `url` in `studio-op.json` and the URL-encoded
card key from Studio, in the form `<origin>/#/tasks/<encoded-key>`. In text,
`snap` prints `running KEY CLI URL`, `accept KEY URL` and
`escalated KEY DATE URL REASON`. The escalation reason stays last and starts
one field later than before. Each `deps` line ends with the waiting card's
URL. Each move confirmation ends with its card's URL. With `--json`, read
`link` in each `card` summary, `snap` progress, escalation and accept-verdict
entry, and `deps` edge. For `move`, read `items[].answer.link`.

A move cannot stop a delivery whose push has started. `move` then prints the
sentence from Studio below the confirmation and exits 0: "This delivery is
already being merged into develop. Moving the card does not stop it." With
`--json`, read `items[].answer.notice`; the field is absent otherwise.

```text
escalated AGT-5114 2026-12-15T10:00:00Z https://studio.example.com/#/tasks/AGT-5114 Needs an Owner decision.
```

In reports to the Owner, make each card a Markdown link using the Studio URL
printed by the CLI. Link each Dossier to its `docs/<name>/index.html` on the
repository host at the project's integration branch, and link any other
repository file using that same host and branch. A bare card key is a
reporting defect. [Operator skill](../../../.agents/skills/operator-guardrails/SKILL.md#reporting-to-the-owner)

Card commands that take `--project` use the Studio project display name to
disambiguate a key. Bulk `create` uses display names from `/api/watch-paths`
and its resolved storage path, never the repository path. Input `id` values
are local labels and are not sent as storage slugs. If omitted, the local id
is the card's one-based position as a string. An optional `summary` string of
at most 1,000 characters becomes the card's planning summary. An optional
`shortVersion` gives the reader up to three sentences in 280 characters. The CLI checks lengths before the first write.

Set `"allowWebAccess": false` on a card in the file or use
`--allow-web-access false` for a single card to turn off web access.
Use `true` to turn it on. The file requires a JSON boolean. A quoted value
such as `"false"` makes `create` exit 2 with `invalid-card` and the card's
local id before it creates any cards. The option accepts only `true` or
`false`. If you omit the field or option, the CLI omits `allowWebAccess`
from the request. Studio enables web access by default for research cards
and disables it for other modes. You can set web access only at creation.

Each card's `title`, `project`, `mode`, `allowWebAccess`, `type` (`bug`, `feature` or `chore`,
default `chore`), `level`, `cli`, `model`, `prompt`, `summary` and `shortVersion` go to the
create route as `title`, the project's watch path, `mode`, `allowWebAccess`, `taskType`,
`thinkingLevel`, `cliType` and `agent`, `model`, `promptMarkdown`,
`summary` and `shortVersion`. A given `model` and `level` are stored as explicit choices. Without
`model`, Studio recommends one and may substitute a quota fallback route.

The fields of a card in the file are `id`, `title`, `project`, `mode`, `allowWebAccess`, `type`
(`bug`, `feature` or `chore`), `level`, `cli`, `model`, `prompt`, `summary`,
`shortVersion`, `dependsOn` and `relatedTo`. Any other field name is refused before the
first card is created: `create` exits 2 with `unknown-field` and names the
card and every unknown field (`body.card`, `body.fields`). The `summary` is
stored by the create request itself, so the brief check finds it when the card
enters Ready; a card without a `summary` is created as before. `dependsOn` and `relatedTo` name local ids of the same file
or keys of existing cards, such as `AGT-4732`; `relatedTo` replaces the card's
related list. `create` validates duplicate ids, unknown local ids, cycles,
`type`, `cli`, `allowWebAccess` and the existence of every named existing card before any mutation (an unknown
card exits 5 with `unknown-card`).

`create` takes each card's stable key from the create answer's `taskKey`
(`{ "id": ..., "taskKey": "AGT-4742", "routing": ... }`). A Studio older than
AGT-4742 answers only `{ "id": ..., "routing": ... }`; then `create` reads
`GET /api/tasks/{id}?project=<name>` and uses `info.key`. If neither names a
key, `create` stops with `created-key-missing` and names the created card's
id in `createdId`. Studio has no
idempotency key for a create. When a create answer is lost (a timeout, an
unreachable Studio or a 5xx), `create` looks for a card with the same title in
the project, created by an operator agent since the request, before it sends
the create again (at most twice); a found card is reported with
`recovered: true`. `create` is still not a transaction: on failure it prints
every `created` key and a recovery note. Run the same file again: a card with
the same title in the same project, created by an operator agent in the last
24 hours and still in Backlog or Ready, is reused (`reused: true`) instead of
created twice. All dependency writes finish before the first promotion to
Ready. File order is preserved within each project.

### Three worked examples

**1. Diagnose a stalled Ready queue.** Select a connection file holding
`{"url":"https://studio.example.test","tokenFile":"operator-token"}` with
the owner-only token file beside it:

```sh
export STUDIO_OP_CONFIG="$HOME/.config/agent-studio/connection.json"
studio-op snap
studio-op queue
studio-op claims --runner central-coding --since 15m
studio-op why AGT-4100
studio-op deps ready
```

`queue` gives one reason per Ready card in dispatch order; `claims` shows what
the server decided for that runner, such as a head card refused every 7
seconds with `completion-pending` while cards behind it wait. A `dependency` reason names the predecessor. A `dispatch-rule` reason retains
the API's distinction between a current rejection and a last observed claim
refusal. A `quota` reason names the wait; `slot` means the project's published
coding pool has no free slot. Read `card` for the predecessor before acting.

For a card in Auto Review, `why` prints the board's live review or integration
status and any available review host placement. A placement line can look
like this.

```text
AGT-4100 review-host: review-host-other-hosts-loaded: Every other review host with a free slot is above its load target; coding host 'central-coding' reviews it. review-host: load gate closed at 3.4 per core (threshold 1.5), load 40.8 on 12 cores.
```

`different-review-host-preferred` means the review waits up to five minutes
for the named idle host; `different-review-host-required` means the project
requires host separation. See
[Review host placement](../../system/domains/review.md#review-host-placement-d19-a-agt-3069).

An `admission` reason with `host-start-memory` means the machine just received
runs that still need their memory. The line names the figures and the time of
the next check; no action is needed. See
[Host capacity](../../system/domains/pipeline.md#host-capacity-memory-for-run-starts-agt-5431).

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

The response maps `parser` and `consumer` to their generated stable keys,
for example:

```json
{ "ok": true, "command": "create", "cards": [
  { "localId": "parser", "key": "DEMO-41", "project": "Demo App" },
  { "localId": "consumer", "key": "DEMO-42", "project": "Demo App" } ] }
```

Without `--json` the same result reads `parser -> DEMO-41 Ready` and
`consumer -> DEMO-42 Ready`. The second card's dependency is stored before
either card reaches Ready, and `DEMO-41` stands before `DEMO-42` at the front
of Ready.

**3. Send a review follow-up and monitor it.** Put the requested change in
`follow-up.md`, then queue it and inspect its eventual acceptance:

```sh
studio-op continue AGT-4100 follow-up.md high codex '<installed model>'
studio-op watch --json --interval 2 --timeout 60
studio-op card AGT-4100
studio-op accept AGT-4100
```

If the card exists and its review evidence is red or missing, `accept` prints
the reason to stderr and exits 7. A missing card returns exit 5.

- **Read the card before using `top`.** Use `studio-op card <key>` and limit
  routine reordering to cards still in `2-ready`. Use the default `top`
  checks because `--force` can move a card out of a live run or review.
  After a re-offer or dependency change, allow a claim poll before reordering
  (about three minutes in the 08.12.2026 measurement). On 07.12.2026, one bulk call
  moved 15 cards and interrupted a run and a review.

### Recognise a held publication

Run `studio-op card <card-key>`. A runtime compatibility hold appears in
`parked=` (or `parkedReason` with `--json`) as a status and its detail. The board
shows a Parked badge, and card detail shows **Publication held for runtime
compatibility**. Look for `runtime-compatibility-unavailable`,
`runtime-compatibility-incompatible` or `runtime-compatibility-changed`.

For unavailable or changed evidence, check the deployed reader records with
`studio-op get /api/operator/runtime-compatibility/readers`. If Studio reports
that it needs an absolute artifact directory, follow the
[runtime catalog runbook](networked-deploy.md#runtime-compatibility-catalog).
Reviewed deliveries waiting for a catalog resume through the integration queue
once their readers resolve. A wait that reaches six hours is escalated and can
be retried with **Retry integration** after the evidence is restored. Deferred
pushes on Accepted cards are retried by the push backstop. While the catalog
file is missing, it spaces publication attempts with a delay that doubles
from 30 seconds to 10 minutes. The backstop checks these cards every 15 seconds,
and a catalog that appears bypasses the delay on the next check.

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

#### Raw task API

- **Send a registered client identity on every mutating API request.**
  `studio-op` sends its configured identity. Raw clients send `X-Client-Id`
  with their registered ID. Check the HTTP status and error body because an
  unknown client receives HTTP 401 with `client-unknown`.
- **Use `promptMarkdown`, `project`, and `mode` in the create body.**
  Send the brief in `promptMarkdown`, the project handle or short code in
  `project`, and `"mode": "concept"` for a concept card. A query-string project
  or fields such as `projectId` and `taskType` do not set these values.
  Read back the key prefix, mode and brief after creation because a successful
  response can still leave the card without the intended brief or project.
- **Set the route and dependencies before offering a card.** Use bulk
  `studio-op create FILE` with `cli`, `model`, `level` and `dependsOn`, or
  supply their single-card flags at creation. For an existing draft, use
  `studio-op route` or `PUT /api/tasks/<key>/model?project=<name>` with
  `model` and `thinkingLevel`, set dependencies, then move it to Ready. A runner
  can claim Ready immediately, after which routing returns 409 and moving the
  card can revoke the run while its lease is still present (measured
  06.12.2026: about ten minutes, AGT-4745, AGT-4742).
- **Check how each route selects the project.** `GET /api/tasks?project=`
  resolves a display name, project ID or short code. For create, send the ID
  or short code in the body. If a write to an existing card returns 404,
  verify the project selector accepted by that route before retrying.
- **Use `/api/tasks` routes.** ADR-0058 removed `/api/jobs` without a
  redirect. The `jobId` identifier in C# still names a task route parameter.
- **Confirm concept mode for follow-ups and send amendments after delivery.**
  A raw concept continue that needs mode confirmation returns 400 until the
  caller sends `modeOverride: "concept"`. On a live remote run, a continue can
  save pending intent and show the card in Ready while the lease remains live.
  Verify that delivery finished before sending an amendment (AGT-3017).

The existing advanced operator commands remain available:


| Command | Routes | Notes |
|---|---|---|
| `--version` | none | Prints the version and exits 0, before or after a command. |
| `agent` | none | Runs the memory-only session signer in the foreground, for diagnostics. `login` starts and manages its own resident signer; see [Login](#login). |
| `login [--agent <name>] [--label <text>] [--class <id>]... [--lifetime <value>] [--no-qr]` | `POST /api/auth/operator-sign-in`, `POST /api/auth/operator-sign-in/poll` | See [Login](#login). Sends no credential. |
| `auth status` | `GET /api/operator/decisions?limit=1`, `GET /api/watch-paths`, `GET /api/operator/access`, `GET /api/auth/operator-session/status` for an operator session | Local file checks, identity probe, actor and role, the operations at `click` and `second-factor` (`asksOwner` in `--json`), chosen end, idle end and binding kind. |
| `watch --decisions [--session <label>] [--after <cursor>\|--from-start] [--take-over --reason <text>] [--timeout <s>]` | `POST/DELETE /api/operator/watcher/lease`, `.../heartbeat`, `GET /api/operator/decisions/stream` | See [Decision watcher](#decision-watcher). |
| `triage [--project <p>]` | `GET /api/operator/batch-triage` | Flights, red and isolating members, pending pushes with age, next safe member operation. |
| `eject <card> [--project <p>]` | `POST /api/projects/{p}/batch-gate/members/{card}/eject` | The only member action during isolation. |
| `continue <card> --prompt-file <f> [--mode continue\|steer\|extend] [--reason] [--base-ref] [--model] [--cli] [--thinking]` | `POST /api/tasks/{card}/attention`, `POST /api/tasks/{card}/continue` | Studio starts from the card's latest result ref and returns it as `base`. |
| `move <card> <lane> [--run-intent revoke\|steer] [--reason <text>]` | `.../attention`, `POST /api/tasks/{card}/move` | Refuses the accepted lanes with `use-accept`. A move to `7-archive` (or `archive`) needs `--reason`; see [Archive](#archive). To cancel a waiting integration round, see [Take back a queued integration round](#take-back-a-queued-integration-round). |
| `accept <card> [--reason <text>]` | `GET /api/tasks/{card}`, `GET .../review-projection`, `.../attention`, `.../move`, `POST /api/operator/log` | See [Accept](#accept). |
| `accept --batch <items.json> [--source <text>] [--project <p>] [--no-wait]` | `POST` and `GET /api/auth/operator-session/batches` | Override acceptances for the Owner's confirmation; needs an elevated operator session with `cards.accept-override`. Each item is `{ "card", "reason", "reservation", "project" }`; see [Archive](#archive) for the batch flow. |
| `archive <card>... --reason <text>` | `.../attention`, `POST /api/tasks/{card}/move` per card | See [Archive](#archive). |
| `archive --batch <items.json> [--source <text>] [--project <p>] [--no-wait]` | `POST` and `GET /api/auth/operator-session/batches` | Only cards whose archive discards unintegrated delivery, for the Owner's confirmation; needs an elevated operator session with `cards.archive-override`. See [Archive](#archive). |
| `create --project <p> --title <t> [--ready] [--prompt-file <f>] [--type bug\|feature\|chore] [--cli <cli>] [--mode <mode>] [--allow-web-access true\|false] [--model <model>] [--thinking <level>] [--depends-on <key>]... [--id <slug>] [--summary <text>] [--short-version <text>]` | `GET /api/watch-paths`, `POST /api/tasks/`, on an older Studio without `taskKey` `GET /api/tasks/{id}`, with `--depends-on` also `PUT .../references` and a fenced `.../move` | `--ready` creates in `2-ready`, otherwise `0-backlog`. `--mode`, `--model` and `--thinking` are the bulk file's `mode`, `model` and `level`. `--allow-web-access` sets `allowWebAccess` at creation. Research cards default to web access on. Every `--depends-on` card must exist; a card with dependencies is created in Backlog, gets its edges, and only then moves to Ready. `--short-version` sets the first text readers see, up to three sentences and 280 characters. `--summary` sets the planning summary (at most 1,000 characters). Prints the new card key, from the answer's `taskKey` or the detail's `info.key`. |
| `title <card> <title>` | `.../attention`, `PUT /api/tasks/{card}/title` | |
| `attempts <card> [--project <p>]` | `GET /api/attempts/tasks/{card}`; for a legacy card without attempts under its key, the same route with its task key or id | Current (`*`) and earlier run and review attempts: state, outcome, runner, start, lease expiry, pending completion and since when, result branch, terminal reason. See [Single-card operations](#single-card-operations). Needs `workspace.operate`. |
| `park <card> --reason <text> [--stop]` | `GET /api/attempts/tasks/{card}`, `.../attention`, `POST /api/tasks/{card}/park`; with `--stop` and a live run first `POST /api/tasks/{card}/stop` | Holds the card out of dispatch in its lane. `run-live` (6) with a live run and no `--stop`. Operation `card.requeue`. |
| `unpark <card>` | `.../attention`, `POST /api/tasks/{card}/unpark` | Returns the card to dispatch; says so when it was not parked. Operation `card.requeue`. |
| `exclusive <card> on --reason <text>` / `exclusive <card> off` | `.../attention`, `PUT /api/tasks/{card}/exclusive` | `on` marks the card to run alone in its project with a one-line reason (8 to 500 characters); `off` clears the mark and says so when there was none. Operation `card.exclusive`. See [Single-card operations](#single-card-operations). |
| `improvement <card> --loss <key> --target <minutes>` / `improvement <card> --clear` | `.../attention`, `PUT` or `DELETE /api/tasks/{card}/improvement` | Names the loss the card should reduce and the target in minutes per finished card, or removes both. An unknown key prints the known ones; `improvement-fixed` (6) once the card is live. The routes need `project.cards.write`. Operation `card.improvement`. See [Improvements](../improvements.md#improvement-of-a-card). |
| `brief <card> [--file <f>]` | `GET /api/tasks/{card}`; with `--file` also `GET /api/attempts/tasks/{card}`, `.../attention`, `PUT /api/tasks/{card}/files/prompt.md` | Prints the brief; `--file` replaces it (up to 256 KB) and prints a short diff. `run-live` (6) while a run is live. |
| `delete <card> --yes [--reason <text>]` | `GET /api/tasks/{card}`, `GET /api/attempts/tasks/{card}`, `.../attention`, `DELETE /api/tasks/{card}` | Drafts that never started only. `data.delete`, `second-factor` by default: prints the confirmation link and exits 12; with `--wait` it waits for the Owner and repeats the request. |
| `short-version <card> [text]` | `GET /api/tasks/{card}` to read, `.../attention` and `PUT /api/tasks/{card}/short-version` to replace | Optional project flag. The command prints the text and marks generated text. Manual text takes priority. |
| `summary <card> <text>` | `.../attention`, `PUT /api/tasks/{card}/summary` | The planning summary, at most 1,000 characters; Studio refuses it while a run is live (`task-running`, 6). |
| `capacity` | `GET /api/operator/capacity` | Includes current claim holds with executor, code, reason and start time for readers with workspace-wide access. |
| `backups` | `GET /api/operator/backups` | Installation backup state and warnings (AGT-3574); the off-host target and key fingerprints are shown only with installation-wide operate permission, and host paths in error text read `<path>` without it (AGT-3737). |
| `security [--soon]` | `GET /api/security/posture` | Read only. The installation security view ranked by severity; `--soon` lists only what needs action within 14 days, in the text and the `--json` findings (`soonOnly: true`; the summary keeps the installation-wide counts). Needs `security.posture.read`, which the `operator-agent` role holds. |
| `routing` | `GET /api/model-selection/policy`, `GET /api/operator/capacity` | Central model selection policy and pins. |
| `role list [--workspace ID]` | Role catalogue and reports | Lists every role in the selected workspace. See [Roles](#roles). |
| `role activate ROLE [--workspace ID] [--reason TEXT] [--approval ID]` | Role change request | Starts the role in shadow after approval in [Needs you](#roles). |
| `role pause ROLE [--workspace ID] [--reason TEXT] [--approval ID]` | Role change request | Pauses scheduling after approval in [Needs you](#roles). |
| `role resume ROLE [--workspace ID] [--reason TEXT] [--approval ID]` | Role change request | Resumes scheduling after approval in [Needs you](#roles). |
| `role deactivate ROLE [--workspace ID] [--reason TEXT] [--approval ID]` | Role change request | Revokes grants and keeps history after approval in [Needs you](#roles). |
| `role set ROLE ATTRIBUTE=VALUE [--workspace ID] [--reason TEXT] [--approval ID]` | Role change request | Changes one attribute after Owner approval. See [Roles](#roles). |
| `member list [--project P] [--role R] [--search TEXT]`, `member show @handle` | Instance collections and detail | Reads team member instances. See [Team members](#team-members). |
| `member create`, `member rename`, `member pause`, `member resume`, `member retire` | Instance create, identity and lifecycle | Uses an active Owner browser session. See [Team members](#team-members). |
| `member memory`, `member memory forget`, `member memory promote`, `member decisions`, `member log` | Instance notes, decision and log routes | Reads memory, queues a note deletion or drafts a project rule card. See [Team members](#team-members). |
| `routing drill [--project <p>] [--pipeline-type <type>] [--dry-run]` | `GET /api/model-selection/drill` | Dry run of model switching with fake quotas; invokes no model and writes no receipt. Lists missing Token Economy equivalents and the short-step reserve. Exits 1 when the drill fails. |
| `routing set-step --project <p> (--step <id>... \| --match <regex>) --cli <cli> --model <model> --thinking <level> [--category <type>]... [--pin-mode <mode>] [--dry-run] [--reason <text>]` | `POST /api/projects/{p}/step-routes`, `POST /api/operator/log` | Set the model of review steps in one project at once and record it in the operator log with its undo id. See [Routing](#routing). |
| `routing changes --project <p>` | `GET /api/projects/{p}/step-routes` | The project's last 50 step route changes, newest first, with id, time, actor, route, steps and undo state. |
| `routing receipt <request> --project <p> [--attempt <review attempt>]` | `GET /api/projects/{p}/operator-admission/route-change/requests/{id}` | The request and the observed CLI and model usage of the review attempt. |
| `routing apply <request> --project <p> [--approval <id>]` | `POST /api/projects/{p}/operator-admission/route-change/requests/{id}/apply` | `project.route-request.apply`, `free` by default: applies at once. At `click` or `second-factor` it prints the confirmation link and exits 12. |
| `routing extend <request> --project <p> --attempt <review attempt> [--approval <id>]` | `GET` and `POST .../route-change/requests/{id}/extend` | Extend an applied route to future plans after a matching receipt. At `click` or `second-factor` it prints the confirmation link and exits 12; redeem with `--approval`. |
| `routing undo <id> --project <p> [--approval <id>] [--reason <text>]` | A step route change `sr-...`: `POST /api/projects/{p}/step-routes/{id}/undo`, `POST /api/operator/log`. A scoped route request: `GET` and `POST .../route-change/requests/{id}/undo` | A step route change restores every step it changed, or none: a step a later write changed refuses with `target-changed` (exit 6); undo the newer change first. A repeated undo answers `replay: true` and changes nothing. A route request restores its saved route; at `click` or `second-factor` it prints the confirmation link and exits 12, redeem with `--approval`. |
| `routing prefer <claude\|codex> --until <time\|N%> [--until <time\|N%>] [--keep <key>]... [--keep-file <file>] [--project <p>] [--reason <text>]`, `routing prefer --off`, `routing prefer` | `GET`, `PUT` and `DELETE /api/model-selection/policy/provider-preference`, `POST /api/operator/log` | The provider preference of central model selection; see [Provider preference](#provider-preference). Without arguments it prints the current setting and whether it applies. |
| `post-merge lift-stop --project <p> --reason <text> [--run <id>] [--approval <id>]` | `POST /api/projects/{p}/develop-check/lift-environment-stop` | `post-merge.stop-lift` (level at least `click`): without `--approval` it prints the confirmation link and exits 12; repeat the same command with `--approval`, or run it with `--wait`. See [develop stop from an environment fault](../develop-stop-environment-fault.md). |
| `post-merge run-again --project <p> --reason <text>` | `POST /api/projects/{p}/develop-check/fresh-run` | `gate.rerun` (T1): one fresh post-merge run of the current develop tip, even when it has a receipt. |
| `preflight restart\|deploy` | `GET /api/operator/preflight/{operation}` | Exit 8 with the named blockers. |
| `deploy integration-switch-window --until <UTC timestamp>` | `POST /api/operator/deploy/integration-switch-window` | Close speculative integration admission in the outgoing coordinator and report whether integration is still active. The networked deploy uses the approved plan expiry. |
| `deploy plan --target-version <v> [--window <minutes>] [--operator-request <file.json>]` | `POST /api/operator/deploy/plan` | Ordered, expiring plan: drain, Task Server, readiness, Engine, hosts. An `--operator-request` file that is not valid JSON exits 2 (`invalid-json`) before any request. |
| `hosts` | `GET /api/clients`, `GET /api/operator/coding-capacity`, [`GET /api/operator/hosts`](../operator-api.md#runner-hosts) | Every runner identity in one block; see [Runner hosts](#runner-hosts). |
| `host drain <runner>` | `GET /api/clients`, `POST /api/clients/{id}/drain` | `host.drain` (T1): the runner identity claims no new run or review; running work finishes. |
| `host status <runner>` | `GET /api/clients`, `GET /api/clients/{id}/drain-status` | Shows drain state and active leases. A current claim hold adds its code, reason and start time and shows `held` when the runner is outside a drain. A [pause after failed preparations](../remote-hosts.md#pause-of-a-host-after-failed-preparations) shows `paused` with its reason, end and failed cards. |
| `host resume <runner>` | `GET /api/clients`, `POST /api/clients/{id}/resume` | `host.resume` (T1): lifts the drain and ends a pause after failed preparations. A drain that ends in retirement stays. |
| `host set <runner> --load-threshold <x>\|default` | `GET /api/clients`, `PUT /api/clients/{id}/runner-capacity` | The central claim load threshold; see [Runner hosts](#runner-hosts). Needs `workspace.settings.write`, the permission of the slots. |
| `host reprobe <runner> (--capability <key> \| --cli <name>)` | `GET /api/clients`, `POST /api/clients/{id}/capabilities/reprobe` | `host.inspect` (T0): the runner re-probes one capability on its next claim answer. `--cli claude` means `provider-auth:claude`. |
| `log [--project <p>] [--after <cursor>]` | `GET /api/operator/log` | |
| `log append --project <p> --kind observed\|decided\|did\|handoff (--text <t> \| --text-file <f>) [--card <key>]... [--audit <id>]...` | `POST /api/operator/log` | |
| `doc new --project <p> --title <t> [--summary <s>] [--kind <k>] [--area <a>] [--tag <t>]... [--body-file <f>] [--format markdown\|html] [--slug <s>]` | `POST /api/projects/{p}/dossiers` | A draft Dossier in a new `docs/<slug>/` folder; prints key, id, path and revision. See [Dossiers](#dossiers). Operation `dossier.create`. |
| `doc publish <file> --project <p> (--new --title <t> [--kind] [--area] [--tag]... [--summary] [--slug] \| --id <id> [--revision <r>])` | `POST /api/projects/{p}/dossiers`; with `--id` also `GET /api/projects/{p}/dossiers/{id}` and `PUT /api/projects/{p}/dossiers/{id}/page` | A local `.html` or `.md` page (at most 2 MiB) as a new draft or as the page of an existing Dossier. Operations `dossier.create` and `dossier.publish`. |
| `doc set <id> --project <p> [--kind <k> [--state <s>] [--reason <r>]] [--area <a>] [--tag <t>]... [--clear-tags] [--title <t>] [--summary <s>] [--revision <r>]` | `GET /api/projects/{p}/dossiers/{id}`, `PUT /api/projects/{p}/dossiers/{id}/fields` | Kind, area, tags, title and summary. Operation `dossier.set`. |
| `doc move <id> --to <state> --reason <text> --project <p> [--revision <r>]` | `GET /api/projects/{p}/dossiers/{id}`, `POST /api/projects/{p}/dossiers/{id}/move` | A state of the Dossier's kind, or a status without a kind; the reason goes into its history. Operation `dossier.move`. |
| `doc delete <id> --project <p> [--revision <r>]` | `GET /api/projects/{p}/dossiers/{id}`, `DELETE /api/projects/{p}/dossiers/{id}?expectedRevision=<r>` | Removes a Dossier that is still a Draft, its `docs/<slug>/` folder included, in one managed commit. A Dossier outside the Draft column exits 6 (`not-draft`) and can be archived with `doc move`. In `public-demo-readonly`, the DELETE returns HTTP 403 with `error: execution-disabled` and `admissionPath: start` before the write. The chat Undo of a `document.create` uses the same service. Operation `data.delete`, like deleting a card. |
| `doc decide <key> <decision-id> [--project <p>] [--option <id>] [--reason <text>]` | `GET /api/workbenches`, `POST /api/projects/{p}/dossiers/{id}/decisions` | Record a choice for an Open or Assumed decision. Operation `dossier.decision`. |
| `doc confirm-assumed <key> [--project <p>] [--all]` | `GET /api/workbenches`, `POST /api/projects/{p}/dossiers/{id}/decisions` | Confirm a document's sole Assumed decision, or use `--all` for several. Operation `dossier.decision`. |
| `doc list [--project <p>] [--kind <k>] [--area <a>] [--tag <t>]... [--status <s>]` | `GET /api/workbenches` | One line per Dossier: key, kind label from Studio and state (or status), title, tags. `--json` has both `kind` and `kindLabel`. |
| `doc show <id> --project <p> [--page]` | `GET /api/projects/{p}/dossiers/{id}` (with `--page` `?page=true`) | Fields, revision, cards done of total, Open and Assumed counts, decisions and history; `--page` prints the page. |
| `doc board [--project <p>] [--kind <k>] [--area <a>] [--tag <t>]... [--status <s>]` | `GET /api/dossiers/kinds`, `GET /api/workbenches` | The Dossiers grouped by the five board columns, each with its count, cards done of total and open decisions. |
| `magazine publish <file.md> [--scope <scope>] [--slug <slug>] [--team-member <name>]` | `GET` and `PUT /api/magazine/{scope}/{slug}` | See [Magazine](#magazine). Needs `magazine.write`, which the `operator-agent` role holds. |
| `goal list --project <p> [--type outcome\|guardrail]` | `GET /api/projects/{p}/goals` | Guardrails by rank, then Outcomes: key, type, state, rank and hard limit or health, owner, title; then the goal files that do not parse. See [Goals](#goals). |
| `goal show <key> [--project <p>]` | `GET /api/projects/{p}/goals/{key}` | Fields, history and the Dossiers that serve the goal. Without `--project` the short code before `-G` names the project. |
| `goal new --project <p> --type outcome\|guardrail --title <t> --owner <team member> [--contributor <team member>]... [--reason <text>]` | `POST /api/projects/{p}/goals` | Outcome: `[--measure <m>] [--target-date yyyy-MM-dd]`, starts `proposed`. Guardrail: `--check <what> --frequency <f> --threshold <t> --consequence <c> --rank <n> [--hard-limit] [--review-date yyyy-MM-dd]`, starts `defined`. A flag of the other type exits 2. Owner only. |
| `goal set <key> [--title <t>] [--owner <team member>] [--contributor <team member>]... [--clear-contributors] [--measure <m>] [--target-date <d>] [--check <what>] [--frequency <f>] [--threshold <t>] [--consequence <c>] [--review-date <d>] [--rank <n>] [--hard-limit\|--no-hard-limit] [--confirm-threshold] [--reason <text>]` | `GET /api/projects/{p}/goals/{key}`, `PUT /api/projects/{p}/goals/{key}`, `PUT /api/projects/{p}/goals/{key}/governance` | Owner only. Reads the goal and sends its revision. `--rank`, `--hard-limit`, `--no-hard-limit` and `--confirm-threshold` go to the governance route and need `--reason`. With both kinds the fields go first. A 403 from the governance route exits 4 with `owner-only`. |
| `goal move <key> --to <state> --reason <text>` | `GET /api/projects/{p}/goals/{key}`, `POST /api/projects/{p}/goals/{key}/move` | The reason is one line of 1 to 500 characters. A move the state machine does not allow exits 6 (`invalid-transition`). A move of an Outcome to `active` without a responsible member exits 6 (`responsible-missing`). Bringing an achieved or closed Outcome back with `--to active` is Owner only ([Archive and return](../goals.md#archive-and-return)). |
| `goal milestone add KEY --title TEXT --due yyyy-MM-dd [--criterion TEXT ...]` | `POST /api/projects/{p}/goals/{key}/milestones` | Adds a planned milestone. |
| `goal milestone edit KEY M1 [--title TEXT] [--due DATE] [--criterion C1=TEXT ...]` | `PUT /api/projects/{p}/goals/{key}/milestones/{id}` | Edits a planned milestone. |
| `goal milestone check KEY M1 C1 --done true\|false [--evidence-ref REF]` | `POST /api/projects/{p}/goals/{key}/milestones/{id}/criteria/{cid}` | Checks or reopens a criterion. |
| `goal milestone move KEY M1 --to-due DATE --reason TEXT` | `POST /api/projects/{p}/goals/{key}/milestones/{id}/move` | Records a date move. |
| `goal milestone reach KEY M1` | `POST /api/projects/{p}/goals/{key}/milestones/{id}/reach` | Reaches a milestone with all criteria done. |
| `goal milestone miss KEY M1 --reason TEXT` | `POST /api/projects/{p}/goals/{key}/milestones/{id}/miss` | Records a missed milestone. |
| `goal journal add <key> --text <text> [--ref <ref>]... [--project <p>]` | `POST /api/projects/{p}/goals/{key}/journal` | Writes an `operator` entry in the [goal journal](../goals.md#journal). The text is 1 to 4000 characters, at most 20 refs (card keys, decision ids, milestone ids or `MS-` ids). Studio sets the time and the author and copies the entry to the operator log. Needs the operator role and `project.cards.write`. |
| `goal continue <key> --check <what> --frequency <f> --threshold <t> --consequence <c> --rank <n> [--hard-limit] [--title <t>] [--review-date <d>] --reason <text>` | `GET /api/projects/{p}/goals/{key}`, `POST /api/projects/{p}/goals/{key}/continue-as-guardrail` | Owner only. Continues an achieved Outcome as a new Guardrail and prints both keys. |
| `doc set <dossier> [--project <p>] (--goal <key>... \| --clear-goals)` | `GET /api/projects/{p}/workbenches`, `PUT /api/projects/{p}/workbenches/{id}/goals` | Replaces the goals a Dossier serves. `<dossier>` is the folder id or the key (`AGT-W12`); a key is looked up in the Dossier list and also names the project. Without `--goal` or `--clear-goals`, `doc set` changes the Dossier fields (row above); goal flags and field flags in one call exit 2 (`invalid-option`). |

### Runner hosts

`studio-op hosts` (AGT-4781) prints one block per runner identity: enrolled
runner ids and identities a runner daemon reported from. People, retired
identities and unreadable identity files are left out.

```text
central-coding runner_example coding, admitting, heartbeat 2026-12-06T23:59:40Z (20 s ago)
  slots      1 used of 8 configured (bootstrap 4, adopted 8)
  load gate  open since 2026-12-06T08:00:00Z: 0.84 per core, threshold 2.00 (central)
  accepts    claude/claude-opus-5-5 unavailable, probed 19 min ago: The provider refused this model for the host login.
             claude/claude-sonnet-5-5 ready, probed 3 min ago
```

- The first line holds the name, id, kind (`coding`, `review`, `gate`,
  `integration` or `post`), mode (`admitting`, `held since`, `drained since`, `retiring`) and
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
   Login makes the session the active credential of the config file in use
   (the default `studio-op.json`, or the file `--config` or
   `STUDIO_OP_CONFIG` names; it never copies one over the other): it sets
   `"credential": "operator-session"` and removes a `tokenFile`, which would
   outrank the session, and says so (`removedTokenFile` in `--json`). It reads
   the selection back and prints `Active credential: operator-session (<file>)`
   (`activeCredential` in `--json`); if the config still selected another
   file, it fails with `login-credential-not-active` instead of reporting a
   switch. It reports the actor, the delegating Owner, the chosen end and the
   classes. The token is never printed; every later line masks it.
6. records the Studio origin it signed in to in `operator-session-origin`
   beside the session file (`origin` in `--json`). Login signs in only to the
   config `url`; every later command sends the session only to the recorded
   origin. A session written before origins were recorded belongs to the
   config `url`.

Login refuses before any request with `login-credential-outranked` (exit 2)
when `STUDIO_OP_TOKEN`, `AGENT_STUDIO_API_TOKEN` or `--token-file` is set:
each outranks every config credential, so the new session would never be
used. Unset the variable or drop the option, then run login again.

After writing the session, login reads `GET /api/operator/decisions?limit=1`
once with it. A 403 there means the operator agent has no role binding: the
session is valid and signed, and Studio still refuses every call. Login then
prints the fix (`roleBinding: "missing"` in `--json`): the Owner adds a
binding in **Settings > Access > Role bindings**, role **Operator agent**,
workspace scope. `auth status` prints the same hint beside
`Server: not authenticated (permission-denied)` and exits 4.

A denied sign-in exits 13 (`sign-in-denied`), an expired code 14
(`sign-in-expired`). A denial, expiration or attachment refusal preserves the
existing session file. Login needs
HTTPS or a loopback address (`token-requires-https`, exit 3). ES-4 keeps the
private key only in resident memory. Commands and streams sign through a
mode-600 socket or, on Windows, a named pipe with a user-only ACL (Windows
PowerShell provides the transport). On Unix the resident creates a private
socket directory (mode 700) under `XDG_RUNTIME_DIR`, the system temp
directory, or `/tmp`, in that order, and checks the complete endpoint's byte
length before binding. `operator-session-agent.json` stores only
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
When a renewal answer is lost (a timeout, a dropped connection or a 5xx), the
resident retries on its next check with the same next key. For two minutes
after a renewal Studio still accepts a proof from the replaced key for exactly
one request: a `POST` to `/api/auth/operator-session/renew`. A retry proven by
it for the key Studio already holds gets the same renewal again; it cannot
rotate to any other key. On every other route the replaced key gets 401
`dpop-key-mismatch` at once, also inside the grace (AGT-4813). After that grace, a refused retry makes the
resident check whether Studio holds the next key and keep it. So a lost
answer does not end the session (AGT-4734).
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
   by a dead process is replaced. The lock belongs to the home, not to the
   selected config file: run one watcher per home, and give the AGT-DEV and
   AGT-PROD watchers separate OS users when both run at once;
2. takes the installation's watcher lease; a watcher on another machine gets
   409 `watcher-active` and exits 9 with `scope: server-lease`, the holder, its
   session label and its last heartbeat;
3. renews the lease at the heartbeat interval Studio returns. A heartbeat
   answered 409 or 404 (taken over or gone), 401 (session ended) or 403
   (refused) loses the lease at once; a 5xx answer or a lost connection is
   retried with backoff (1, 2, 4, 8 seconds, at most the heartbeat interval)
   four times, and then the lease counts as lost too, because Studio lets an
   unrenewed lease expire. A lost lease exits 28 with the cause as `reason`
   (`watcher-lease-lost`, `session-ended`, `permission-denied`,
   `heartbeat-failed`);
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
projection. For an existing card, `accept-refused` returns exit 7 and lists
every refusal reason. A missing card returns exit 5. The CLI uses the
`acceptanceHint` of the projection. For a server that does not send it, the CLI
applies the same rule to the card and the projection.

| Reason | When |
|---|---|
| `not-in-human-review` | The card is not in `5-human-review`. |
| `decision-card` | Decision cards stay with the Owner. |
| `decision-open` | A park for a human decision, an agent question or an unanswered steer (the blocker types the acceptance rail holds), an escalation, an `escalate` or `pending` orchestrator verdict, or an unanswered steer. |
| `evidence-missing` | No review attempt, or build and test evidence not proven and no `docs-only` evidence class for the latest review. |
| `evidence-red` | The latest review is not `Pass`, build or tests failed, an aspect blocks, the delivery gate failed, or the verdict is reissue. |
| `evidence-disputed` | The latest local review reports concerns. |

A documentation-only delivery whose review plan had no applicable build/test
gate can carry the `docs-only` evidence class instead of build and test
evidence (AGT-5228). The CLI reads it from the projection's
`acceptanceEvidence`; it counts only when it is satisfied and names the latest
review attempt. The result's `evidence.evidenceClass` is then `docs-only`, and
Studio writes the class to the card timeline when the move lands. The rule is
described in the acceptance section of
[docs/system/domains/tasks.md](../../system/domains/tasks.md).

When the evidence is green, the CLI requests a move to `6-completed`. Studio
enforces its completion checks, including integration proof. If Studio refuses
with `completion-content-gap`, the CLI reports `accept-refused` with reason
`evidence-missing` and exits 7. After a successful move, the CLI attempts to
append a `did` entry to the operator log recording the acceptance as the
operator agent's verdict. The card timeline names the token's own actor.

The confirmation ends with the card's Studio URL. With `--json`, the single
card result has a top-level `link`, and `accept KEY...` puts each link in
`items[].answer.link`. For an override batch, each inspected item has an
`items[].link` and its result line ends with that URL. Unresolved batch
items have a null `link`.

```text
Accepted AGT-5114 as the operator verdict: review review_77 pass, build and tests passed. https://studio.example.com/#/tasks/AGT-5114
```

### Move to Ready

`studio-op move KEY 2-ready` reads the card after Studio accepts the move and
polls about every two seconds for up to 15 seconds. It reports the observed
lane when the card reaches `1-preparation` or is in `2-ready` or later with
no `pending` or `running` brief check. If the card returns to
`1-preparation` with status `findings`, the command prints each finding's
item, quote and proposal and exits 16. If the outcome is still unresolved at
the deadline, it reports the last known lane and the unresolved check, then
exits 0.

For Ready moves, `--json` reports the last known lane in
`items[].answer.lane`, the latest brief-check record in
`items[].answer.briefCheck` (or `null`), and the timeout flag in
`items[].answer.briefCheckUnresolved`. The original move response remains
in `items[].answer.answer`. The lane-first form `move 2-ready KEY...` moves
and checks each card in order and exits 16 if any reported outcome is held
and all requests succeed.

### Take back a queued integration round

A failed second integration can queue an agent round for a card whose delivery
is already on the integration branch. Take the round back and return the card
to Human Review with one move:

```bash
studio-op move AGT-5784 5-human-review --run-intent revoke
```

Studio checks Git during the move. When the integration commit of the current
delivery is on the integration branch and no agent run has started since the
round was queued, Studio removes the waiting follow-up of the round and its
start base, the recorded conflict of this delivery, and the `next-attempt` mark
on the contained commits. The card counts as integrated again. Its timeline
gets one `integration_round_taken_back` event that names the integration
commit. A follow-up that you saved after the round was queued stays.

- **The card already left Ready.** If an earlier move took the card to
  `1-preparation` or `4-auto-review` and left these records behind, move it to
  `5-human-review`. That move repairs the records; `--run-intent` is not needed.
- **The delivery is not on the integration branch.** Studio refuses the move to
  Human Review with 409 `integration-dead-end` and keeps the records of the round.
- **An agent run has started since the round was queued.** Studio keeps the
  records. The move to Human Review then follows the normal delivery check.

From `2-ready`, always pass `--run-intent revoke`. Without it Studio still
checks Git for the move, but keeps the records of the round.

### Archive

Archiving is a routine operator operation (Owner decision 06.12.2026,
AGT-4743). `studio-op archive AGT-3116 AGT-3117 --reason "Never ran;
superseded by AGT-4724."` moves each named card to `7-archive` with the
reason, which Studio records on the card timeline and in the operator log.
The reason is one line of 8 to 500 characters; without it the command exits 2
with `archive-reason-required` before any request. `studio-op move <card>
7-archive --reason <text>` does the same for one card. Restore with a plain
move back, for example `studio-op move AGT-3116 0-backlog`.

Any card can be archived from any lane, also when its delivery is not in the
integration branch (Owner decision 02.01.2027, AGT-5883). Studio then records
an archive override that names the actor, the reason, the integration status
and the delivery ref. The delivered commits stay on their branch only for the
retention window of the project's branch sweep.

The Owner can raise `card.archive-override` to `click` or `second-factor` in
Settings > Access > Confirmation levels. Studio then refuses a card with
unintegrated delivery with 409 `archive-needs-owner` and, for a Completed card,
records the request on the card (`ownerRequested: true` in the result). The
Owner confirms it on the card detail or from the attention view. The command
archives every other card, prints one line per card, and exits with the code of
the first refused card (6 for `archive-needs-owner`).
`--json` returns `results` with `card`, `archived`, `error`, `message` and
`ownerRequested` per card. No standing grant is needed; see
[operator agent](operator-agent.md#overrides-accept-or-archive-a-card-with-a-written-reason).

`--batch <items.json>` asks the Owner to confirm cards with unintegrated
delivery in one dialog; at level `free` it is not needed. See
[Override batches](#override-batches). A batch item that needs no Owner says
so and names the routine command.

### Single-card operations

These commands replace raw API calls and Studio clicks for one card
(AGT-4782). They use the advanced exit codes: 2 for local input errors, 5 for
a missing card, 6 for the refusals below, 12 for an Owner confirmation.

- `studio-op card KEY` prints the lane, route, parked reason, review verdict,
  integration status, `brief=<status>(<finding count>)` and, for a card marked
  to run alone, `exclusive=<reason> (by <actor> at <time>)`. Cards without a
  brief-check record show `brief=-(0)`. The card line ends with `link=<url>`.
  Status `findings` lists the item, quote and proposal below the summary. With
  `--json`, each entry in `cards` includes the original `briefCheck` record or
  `null`.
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
- `studio-op exclusive AGT-5029 on --reason "Migration touches every module"`
  marks the card to run alone in its project (AGT-5029). While it runs, no
  other card of the project starts, locally or by a remote claim; it starts
  only when no other card of the project runs. Studio stores the mark as
  `task.json.exclusive` with `reason`, `by` and `at` and writes an
  `exclusive_mark_changed` timeline row. A waiting card names the cause in
  `studio-op why KEY`, for example `admission: exclusive task '<id>' is
  running` or `admission: exclusive: waits for 2 running task(s) to drain`.
  `studio-op exclusive AGT-5029 off` clears the mark and writes a timeline
  row too. Studio refuses a Completed or Archived card (`card-terminal`), a
  planning or research card (`card-read-only`) and a card in run admission
  (`card-exclusive-busy`). A running card can be marked; the mark then holds
  new starts until the run ends.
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

The first line is `Batch <id>: Owner confirmation at <link>`. In text mode
it is the first stdout line, written through before any wait, so it shows
behind `| head` or in a captured log while the command still waits; with
`--json` it goes to stderr at once, and the JSON result carries `link`. Give
the Owner the link. The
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
`skipped` with its reason. `--no-wait` returns right after submitting, so an
agent can hand the link to the Owner; open the link to follow the batch.

Exit codes. The command exits 0 once the batch reaches a final state,
whatever that state is, so read `state` and each item's `state` in `--json`.
A malformed file or item exits 2 (`batch-file-invalid`, `batch-size-invalid`,
`batch-item-invalid`, `batch-target-invalid`). Studio refusals use the one
table in [Exit codes](#exit-codes) for both commands: 401
`operator-session-required` exits 15, 403 `batch-class-required` exits 4,
404 exits 5, 409 exits 6.

### Dossiers

`studio-op doc` creates and maintains Dossiers from the terminal (AGT-4761,
Owner decision S3 of 07.12.2026). Create a Dossier with `doc new`, not with a
concept card, unless you want a full concept round. A page written in a local
session goes into Studio with `doc publish`.

```bash
studio-op doc new --project PROJ-002 --title "Gate retry budget" --kind decision --area gates-and-review
# Created draft AGT-W412 gate-retry-budget (decision draft, column draft) at docs/gate-retry-budget/index.md, revision 3f1c...
studio-op doc publish page.html --project PROJ-002 --new --title "Operator guide" --kind guide --area dossiers-and-documentation
studio-op doc publish notes.md --project PROJ-002 --id gate-retry-budget
studio-op doc set gate-retry-budget --project PROJ-002 --area token-economy --tag security
studio-op doc move gate-retry-budget --project PROJ-002 --to open --reason "Ready for the Owner's decision."
studio-op doc board --project PROJ-002 --area token-economy
studio-op doc list --project PROJ-002 --kind decision --status open --json
```

Use the document key or id for its decisions. `--project` narrows the lookup
when a document id is shared across projects. `doc show ID --project P` lists the
decision ids. `doc decide` defaults to the built option on an Assumed decision,
then to the recommendation. Pass `--option` to choose another listed option
and `--reason` to record a one-line reason up to 500 characters.
`doc confirm-assumed` confirms the sole Assumed decision. If several are waiting,
it exits 2 and lists their ids. Use `--all` for the whole document or
`doc decide KEY DECISION-ID` for an individual choice. A document with zero
Assumed entries needs no write.

Embedded decisions live in `workbench.json` under `openDecisions` or
`decisions`. An explicit `status` wins. The array supplies the default for
older entries, with `resolved` read as Decided and a legacy supersession note
read as Superseded where no explicit status exists. Accepting a linked
implementation card moves an Open decision with a recommendation to Assumed
and records the card and `assumedOption`. Studio retries from the accepted card’s
lane history after a failed write or restart. Studio's Decisions view shows the
document's entries. The workspace Documents list has **Waiting for me**,
grouped by document. Select individual decisions or use Select all, then confirm
the selection. Confirming records `selectedOption`, `confirmedBy`,
`confirmedAt` and history.

Studio and the CLI post to `/api/projects/{p}/dossiers/{id}/decisions` with
`expectedRevision` from the document's `decisionRevision`. Both reads
(`GET /api/workbenches` and the document detail) expose `decisionEntries`,
`openDecisionCount` and `assumedDecisionCount`. The write requires
`project.dossiers.write` and records the authenticated actor. Its `action`
is one of these values.

| Action | Body fields and result |
|---|---|
| `decide` | `decisionId`, optional `option` and `reason`. Records the chosen option. Repeating the same choice on a Decided entry is a no-op. |
| `confirm-assumed` | `decisionIds` or `all: true`, optional `reason`. Confirms the recorded built option. A refused selection leaves the whole document unchanged. A cross-document selection sends one request per document. |
| `edit` | `decisionId`, any of `title`, `question`, `options` (an object mapping ids to labels) and `rationale`, and optional `reason`. A changed Decided entry appends the previous and new values with the actor and time. Open and Assumed edits omit that history entry. |
| `reopen` | `decisionId` and optional `reason`. Clears the Decided entry's active choice, records it in history and returns the entry to Open. |
| `supersede` | `decisionId`, new `replacementId` and optional `reason`. Creates an Open copy and records reciprocal `supersedes` and `supersededBy` links. |

A successful write returns the managed write result with `changed` and the
new descriptor `revision`. A missing revision returns 428. A changed
revision, a dirty checkout or a decision that changed state returns 409
(exit 6). A missing document or decision returns 404 (exit 5). Invalid
options and requests return 400 (exit 2). Refresh the document before retrying
after a conflict.

- **Where it lands.** `doc new` and `doc publish --new` write
  `docs/<slug>/workbench.json` (status `draft`) and the page, `index.md` or
  `index.html`, in the project checkout and commit both in one managed commit
  that Studio pushes to the project branch, as every other Dossier write. The
  slug comes from the title unless `--slug` names it. An existing folder or
  Dossier id is refused with `slug-taken` (exit 6); nothing is overwritten.
  The new Dossier gets the next `PROJECT-W<n>` key at once.
- **Kinds and states.** `--kind` is one of `plan`, `decision`, `research`,
  `guide`, `story` and `goal`. Each kind has its own states, and every state belongs to
  one of the five board columns Draft, Proposed, In delivery, Current and
  Archived. The one map is `backend/Policies/dossier-kinds.v1.json`, served at
  `GET /api/dossiers/kinds`; `doc board` reads its columns from there.

  | Kind | Draft | Proposed | In delivery | Current | Archived |
  |---|---|---|---|---|---|
  | plan | draft | proposed | in-delivery | current | archived |
  | story | draft | proposed | in-delivery | - | done |
  | decision | draft | open | - | decided | superseded |
  | research | draft | - | in-progress | published | outdated |
  | guide | draft | - | - | current | archived |
  | goal | draft | proposed | active | - | done |

  A `goal` document belongs to exactly one goal, and a goal has at most one
  that is not archived. `doc new` and `doc publish --new` refuse the kind;
  link the Dossier with `doc set <id> --goal <key>` first, then use
  `doc set <id> --kind goal`. A write that breaks a rule is refused with
  `goal-document` (exit 6). See
  [The page of a goal](../goals.md#the-page-of-a-goal).

  A Dossier without a kind keeps the develop statuses `draft`,
  `decision-pending`, `active`, `decided`, `documented` and `archived`.
  Studio stores the status beside the kind's state, so the Dossier list keeps
  its sections.
- **Moves.** `doc move` needs `--reason` (one line, at most 500 characters);
  without it the command exits 2 before any request. A state the kind does not
  have is refused with `state-not-in-kind` (exit 2), and the message names the
  allowed states. Each move appends an entry with actor, time and reason to
  the Dossier's `lifecycleHistory`. Archiving a Dossier is routine, like
  archiving a card.
- **Fields.** `--area` must be an area tag (`kind: area`) of the project; an
  empty `--area ''` removes it. `--tag` replaces the facet tags and is checked
  against the tag vocabulary; `--clear-tags` removes them. Unknown ids exit 2
  (`unknown-area`, `unknown-tag`) and name the allowed areas. `doc set --kind`
  maps the state: a draft stays a draft, Research becomes a Plan in
  `proposed` or a Decision in `open`, otherwise the state in the same column.
  When the new kind has no state there, name it with `--state`. Changing an
  existing kind needs `--reason`; the history records it.
- **Revisions.** The Dossier revision is the fingerprint of its descriptor and
  page: `revision` in `GET /api/projects/{p}/dossiers/{id}` (a read from the
  published Wiki snapshot that starts no Git) and in every `doc` answer; the
  viewer read `GET /api/projects/{p}/workbenches/{id}` shows the same value as
  `fingerprint`. `doc publish --id`, `doc set` and `doc move` read the current
  revision first unless `--revision` names one. A Dossier that changed since
  that revision is refused with `stale-revision` (exit 6).
- **Filters.** `--area` and `--tag` match the Dossier's tags like the Studio
  Dossier list filter: every named id must be present. `--status` matches the
  status, the kind's state or the board column. `--json` prints one document
  for scripts.

API limits:

- A page holds at most 2 MiB of UTF-8 (`page-too-large`, exit 2 before any
  request). A page that loads a script or stylesheet from another host is
  refused with `remote-resource` (exit 2); inline it or link to it as a plain
  anchor. Studio shows an HTML page in the same sandboxed frame as every
  Dossier page and renders an `index.md` page with the wiki Markdown renderer.
- The routes need `project.dossiers.write`, which the `operator-agent` and
  `developer` roles hold. The operations `dossier.create`, `dossier.publish`,
  `dossier.set`, `dossier.move` and `dossier.decision` run at level `free` by default.
  `doc delete` is `data.delete` and asks at that operation's level, like
  deleting a card.
- A Dossier with descriptor schema 2 follows its decision gate: `doc move`
  and a kind change refuse it with `schema-unsupported` (exit 6).
- Deriving the status from the cards, a board in Studio and goals are not
  part of `doc`.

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
teamMember: Editor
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
  the optional `teamMember`. Existing article files may use `persona` for
  the same byline. An article file can specify the byline key only once.
- `--scope`, `--slug` and `--team-member` override the front matter. An unknown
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

### Roles

`studio-op role list [--workspace ID]` is read-only and works with a workspace
operator token or operator session. With no workspace flag, the CLI uses the
installation's default workspace or its sole workspace. If neither exists,
pass `--workspace ID` to resolve `workspace-required`. The output includes
catalogue and custom roles with their ID, title, state, autonomy, token
allowance per week, and latest report timestamp in UTC. A role with no
activation is `inactive` and shows its catalogue defaults. `--json` returns
`workspaceId` and `roles` with `id`, `title`, `state`, `autonomy`,
`tokensPerWeek` and `lastReport` (null when there is no report).

```sh
studio-op role list --workspace ws-test
studio-op role activate cost-controller --workspace ws-test --reason "Monitor weekly costs"
studio-op role activate cost-controller --workspace ws-test --reason "Monitor weekly costs" --approval APPROVAL_ID
studio-op role pause cost-controller --workspace ws-test
studio-op role resume cost-controller --workspace ws-test
studio-op role deactivate cost-controller --workspace ws-test
studio-op role set cost-controller signalThreshold=35 --workspace ws-test
```

Each change request prints the confirmation link and exits 12
(`approval-required`). The Owner approves the exact change in **Needs you**
with a second factor. This confirmation level is fixed for role changes.
Repeat the same command with the returned approval ID and
the same workspace, role, attribute and reason, or add `--wait` to the initial
command. The approval is single-use and expires 15 minutes after the Owner
approves. A changed request is refused with `approval-digest-mismatch`. After
success the CLI prints the resulting state and autonomy. `--json` returns
`id`, `state`, `autonomy` and `tokensPerWeek`. Activation starts in `shadow`.

`role set` accepts `autonomy` (A0, A1 or A2 where the role permits it),
`riskAppetite` (low, medium or high), `thoroughness` (1 to 5),
`signalThreshold` (0 to 100), or `focus` as a quoted JSON map of weights summing
to 100, for example `'focus={"quota":60,"cost-per-card":40}'`. Each command
updates one attribute on an existing activation and preserves its other
overrides. Reasons are optional and limited to 500 characters. Steering
activation previews the configured build scope and binds it to the request.
If the scope changes before redemption, request a new approval.

See the [Operator API role operations](../../system/contracts/operator-api.md#list-and-change-workspace-team-members)
for the wire contract.

### Team members

Use `studio-op member` for the commands below. During rollout
`studio-op persona` forwards to the same commands with the same arguments,
stdout and exit status, and prints one deprecation line on stderr.

An Agent role is a versioned template. A team member is an instance at one
installation, workspace or project. Every team member command accepts
`--owner-session-file FILE` and `--json`.

| Command | Behavior |
|---|---|
| `member list [--project P] [--role R] [--search TEXT]` | Prints one row per readable instance, including retired instances. A project filter accepts a project name, ID or short code and selects only instances placed at that project. The role filter takes an Agent role ID. The search matches current and past names and handles. The row includes handle, display name, Agent role and descriptor revision, place kind and ID, state, goals owned, note count, open decision count and budget used. Open decisions include open, draft and deferred records. Goals owned and budget used show `Unavailable` because the instance and memory routes do not supply them. Protected or unavailable note and decision counts also show `Unavailable`. JSON uses `null` for unavailable counts and lists any refused collections under `inaccessibleCollections`. |
| `member show @handle` | Resolves the current or previous handle across readable collections, reads the instance by its stable ID and shows its identity, settings and history. |
| `member create --role R (--project P \| --workspace \| --installation) [--name N] [--from @handle] [--code C]` | Creates at exactly one place. `--code` gives the Owner's second factor for this request. `--workspace` uses the default or sole workspace. Studio uses the team naming strategy unless `--name` supplies an unused name and generates the handle from the name and place. The copy source must be in the destination collection and have the selected Agent role. Studio copies its settings and eligible owner-preference notes. |
| `member rename @handle [--name N] [--handle @alias]` | Changes the name with `--name`, generates the new handle and retains the old handle. The optional legacy `--handle` flag adds an alias. Studio refuses previously used team names and aliases that already identify another member. |
| `member pause @handle [--reason R]`, `member resume @handle [--reason R]`, `member retire @handle [--reason R]` | Sends the lifecycle request and shows the state returned by Studio. |
| `member memory @handle [--kind K]` | Lists project notes with their ID, kind, source, dates and text. Kinds are `owner-preference`, `observation` and `lesson`. |
| `member memory forget @handle N-<n> --reason R` | Reads the note revision and queues a deletion after Studio accepts it. The CLI requires a reason and returns it in JSON. The deletion route accepts the revision and records the deletion in the team member log. The reason stays in the CLI invocation. |
| `member memory promote @handle N-<n>` | Sends the current note revision and prints the Backlog project-rule card key. Repeating the proposal for the same revision returns the existing draft. |
| `member decisions @handle` | Reads decisions and their recorded Owner outcomes, including reasons, actors and links. |
| `member log @handle [--since ISO-DATE-OR-TIMESTAMP]` | Reads the newest page by default. Output includes name changes with their old and new names. JSON includes `nameHistory`, the run log entries and the `nextBefore` cursor. With `--since`, the CLI follows Studio's cursors and returns entries at or after the given time. A date starts at midnight UTC. A timestamp must include a time zone. |

`studio-op member list --project "Agent Studio"` can run with a credential
that has workspace read permission. Changes, installation instance reads and
note, decision and log reads require an active Owner browser session. Studio
returns its refusal if a service-account token lacks authority. Owner session
confirmation for these routes takes place in Studio. Creating or copying
consumes a fresh second-factor confirmation given for exactly that request.
Pass a current authenticator or recovery code with `--code`: the CLI confirms
the create request it is about to send and then sends it. A confirmation given
in Studio for something else does not admit it. Without `--code`, create the
team member in Studio, which asks for the factor in place.

To send requests as the Owner, sign in at the Studio origin configured in
`studio-op.json`. In the browser's storage inspector for that origin, find
the session and CSRF cookie values. Over HTTPS these are
`__Host-agentstudio-session` and `__Host-agentstudio-csrf`. On local HTTP
they are `agentstudio-session` and `agentstudio-csrf`. In a private file
readable and writable only by your user, save a JSON object with `origin`
(scheme, host and optional port), `session` (session cookie value) and `csrf`
(CSRF cookie value). Pass only the file path with `--owner-session-file`.
Keep the file outside the repository and remove it when finished. The CLI
sends the session cookie and CSRF header only to the recorded origin.

For the API fields and permission rules, see the
[instance and memory contract](../../system/domains/tasks.md#team-member-catalogue-and-workspace-activation-pt-1),
the [Owner notes API](../../system/contracts/team-member-notes.md#owner-api) and
the [Owner's team member decisions](../../persona-team/index.html#team-member-owner-decisions).

### Goals

The `goal` commands read and change the goals of a project; `doc set` links a
Dossier to the goals it serves. What a goal is, its states, rank, hard limits
and thresholds: [Goals](../goals.md).

- `goal set`, `goal move`, `goal continue` and `goal milestone` commands read the goal first and send
  its `revision` as `expectedRevision`. Another writer in between makes
  Studio answer 409 `stale-revision` (exit 6); run the command again. `goal
  new` and `doc set --goal` send no revision; a write that collides with
  another one also ends with `stale-revision` (exit 6).
- `goal set` sends the field changes first and then, with the new revision,
  the Owner-only fields to the governance route. When Studio refuses that
  route with 403, the command exits 4 with `owner-only` and says whether the
  other fields were saved.
- `goal move`, `goal continue` and the governance flags need `--reason`: one
  line of 1 to 500 characters, never a token-shaped value. A missing or
  invalid reason exits 2 before any request.
- The writes send `actor: Operator`; `--actor <name>` changes it.
- With `--json`, `goal list` prints `{ project, count, goals, invalid }`,
  `goal show` and the writes print `goal`, `goal continue` prints `outcome`
  and `guardrail`, `goal journal add` prints `entry` and `activityLogged`,
  and `doc set` prints `dossier`, `key` and `goals`.
- `goal journal add` sends no revision: a journal entry adds to the goal
  journal and leaves the goal file unchanged. An empty or too long `--text`
  or more than 20 `--ref` values exit 2 before any request.

### Routing

An operator applies routing changes directly and records them; the Owner is
asked only where work could be lost (Owner direction 06.12.2026, AGT-4746).
Each operation has its own confirmation level (`card.route`,
`card.prompt-append`, `project.step-route.set`,
`routing.provider-preference`), `free` by default; at `click` or
`second-factor` the command prints the confirmation link and exits 12. A
running card is never re-routed and its prompt is never changed.

For an Owner-confirmed route of an unclaimed card pinned to one host, use
`studio-op route <cli> <model> <level> <card> --dry-run --host <runner> --project <project>`.
That preview needs a host whose fresh capability report accepts the CLI and
model for coding in the project (and, for a project that runs remotely, a host
assigned to it). Any other host id answers `host-route-unsupported`, which is
what a plain CLI or model change of a Ready card ran into on 6 December 2026.

To pin the route of a card that is not running, use `route` without `--host`
(see **One card** below). To change the CLI, model and reasoning level of an
unclaimed card without a pin, for example a Ready card that should run on
Claude Code instead of Codex, use `reroute`:

```sh
studio-op reroute claude claude-opus-5-5 high AGT-4740 --project "Agent Studio"
studio-op card AGT-4740 --project "Agent Studio"
```

It is the same as these fenced raw writes, in this order (the CLI first, so
the model is checked against the new CLI):

```sh
studio-op put '/api/tasks/AGT-4740/cli-type?project=Agent%20Studio' '{"cliType":"claude"}'
studio-op put '/api/tasks/AGT-4740/model?project=Agent%20Studio' '{"model":"claude-opus-5-5","thinkingLevel":"high"}'
```

`PUT /api/tasks/{card}/thinking-level` with `{"thinkingLevel":"high"}` changes
the level alone. Studio refuses these writes with 409 once a run has claimed
the card. A failed `reroute` reports the completed cards; running it again is
safe because each write sets the same values.

**One card.** `studio-op route claude claude-opus-5-5 high AGT-12 AGT-13`
pins both cards, if they are not running, as with the board's route editor:
CLI, model, thinking level and pin mode in one write. A hard pin keeps the
card on its route through quota fallbacks and the provider preference.

**Review step models.** `routing set-step` writes the same step setting and
step model selection as the project's pipeline settings
(`PUT /api/projects/{p}/pipeline-step`), for many steps at once, and changes
nothing else of a step (enabled, mode, prompt):

- `--project` names one project; there is no all-projects form.
- `--category` (also `--pipeline-type`, repeatable or comma-separated) names
  the task categories: `task` (the default; chores and untyped cards),
  `bug`, `feature`, `planning`.
- `--step <id>` (repeatable or comma-separated; a unique suffix such as
  `code-quality` works) or `--match <regex>` (case-insensitive, matched
  anywhere in the id) selects among the steps that run a model: the review
  aspects (`aspect-requirement-fit`, `aspect-code-quality`,
  `aspect-code-quality-verify`, `aspect-documentation-impact`,
  `aspect-tests-and-evidence`, `aspect-visual-review`,
  `aspect-concept-fit`), the grade `post-code-review-grade`, conflict
  resolution `post-conflict-resolution` and the other model steps of the
  catalogue. A step that runs no model is refused with
  `step-runs-no-model`, an unknown one with `unknown-step`, a pattern that
  matches nothing with `no-matching-step` (all exit 2).
- `--cli`, `--model` and `--thinking` are required; the thinking level must
  be one the model takes. For review aspects at least one review host must
  accept the model (`host-route-unsupported`, exit 2).
- `--pin-mode` defaults to `preference`; `--dry-run` prints each step's
  current and new route without writing.

Studio keeps each change with the values it replaced and answers its id
(`sr-` and 12 hex digits). `studio-op` writes a `did` entry with the id, the
steps, their previous routes and `--reason` into the project's operator log.
`studio-op routing undo <id> --project <p>` restores the previous values;
`studio-op routing changes --project <p>` lists the ids. Queued review
attempts of the project are replanned after a change and after an undo.

**Scoped route requests.** The confirmed canary flow stays available for a
card: `studio-op route <cli> <model> <level> <card> --dry-run --host <runner> --project <project>`
previews a request that `studio-op routing apply <request> --project <project>`
applies. `routing receipt`, `routing extend` and `routing undo <request>`
work on such requests as before.

### Provider preference

`studio-op routing prefer claude --until 2026-12-08T12:00Z` makes central
model selection prefer Claude for new and waiting coding cards until that
time; `--until 80%` ends it when the preferred provider's most used quota
window reaches 80 percent; with both, the first reached ends it. A time needs
its zone (`Z` or an offset). `--keep <key>` (repeatable) and
`--keep-file <file>` (one key per line or separated by commas, `#` starts a
comment) list cards that keep their provider. `studio-op routing prefer --off`
ends it; `studio-op routing prefer` shows it and whether it applies now.
Setting it again replaces the previous setting.

The preference is the `providerPreference` of the central policy
(`GET /api/model-selection/policy`). When a card is selected for a fresh run
(local pickup, remote claim, Task Server plan and the capacity forecast), and
the card is not kept, not hard-pinned and not on the preferred provider,
selection switches it to its published equivalent on the preferred provider
with rule `operator-switch`; the selection reason names the preference. A card
whose route has no usable equivalent there (no published pair, the target
quota exhausted, no host accepting the model, or the correctness floor) keeps
its own route. The card's stored route is not rewritten. A running card is
never re-routed: a same-session continuation keeps its provider. The setting
needs `workspace.operate`, which the `operator` role holds; `studio-op` logs
the change in `--project`, or in every readable project without it. The
consumer policy itself (`PUT /api/model-selection/policy/consumers/{consumer}`)
stays an installation-wide setting of the Owner.

### Quota and model diagnostics

- Check `studio-op why <card>` and the latest host capability advertisement
  if a `model-acceptance:<cli>:<model>` hold persists after quota resets.
  Fresh usage schedules a model reprobe and a ready advertisement clears the
  stale rejection (AGT-4373). See
  [execution-host model acceptance](../../system/domains/runner.md) for the
  distinction between a quota hold and an account restriction.

- Inspect pacing before changing a route because the Studio can pause new
  starts while usage is at or above the cap multiplied by the elapsed
  fraction of the window, after the first 5 %. A hard pin waits without a
  fallback. Use `studio-op why` and `studio-op quota` when a Ready card says
  the operator switch cannot use a provider because quota is exhausted.
  Read `GET /api/model-selection/policy/pace` and set `steady`, `useBy` or
  `unpaced` with `PUT /api/model-selection/policy/pace/{cli}/{window}`.
  Include an offset-aware `useBy` timestamp for that mode. Keep the cap
  and route urgent work to the other provider.
- Check integration conflict rounds and re-reviews first when usage jumps.
  Read `GET /api/projects/<name>/token-usage/analysis/cards/<taskId>` and
  compare review settlement usage in `logs/remote-review-settlement-*.json`
  with `integration_recovery_queued` in `logs/timeline.jsonl`. AGT-3952
  accounts for review steps in the ledger. Inspect current cache usage
  rather than assuming it is shared between aspects (measured 18.11.2026:
  about 40 % of Claude usage was rework).
- Read `error` and `rawSample` per CLI from `GET /api/cli/quota` before
  rerouting stale readings. Check the host's `claude --version` and
  `codex --version`, then use `POST /api/cli/quota/refresh/{cli}` after
  fixing the cause. A probe can dismiss a trust modal with Esc. Ask the
  operator to decide whether to trust hooks (AGT-2705, AGT-2706).
- Check the running Studio's TokenEconomy package pin against the published
  package and TokenEconomy's main branch before diagnosing an unpriced model
  as a catalogue gap. Check `GET /api/cli/{cli}/models` for the model ID.
  Studio prices usage at read time, so a newer pin can price historical usage.
- Base product claims about provider accounts on API-key use and check the
  provider's terms before use. A customer's subscription login belongs in
  the unmodified CLI on their machine. Keep one Codex `auth.json` per runner
  or serialized stream, with no sharing or hardlinks across concurrent jobs
  or machines. Account for credentials held by the Studio in product claims.

## Exit codes

Every command uses this one table (`tools/studio-op/src/exit-codes.mjs`). A
number never changes meaning; a new meaning takes a new number. AGT-4734
removed two overlaps: the board commands exited 3 for a missing card and 4 for
every refusal, and a Studio 401 exited 3 beside the local credential
refusals. A script written before that branches on the numbers below now.

| Code | Meaning |
|---:|---|
| 0 | Done, or a Ready move whose brief-check outcome is unresolved after 15 seconds. `watch --decisions --timeout`: no event in time. The continuous `watch`: Ctrl-C, SIGTERM or `--timeout`. |
| 1 | Failure: Studio 5xx, an unexpected error, `top-not-applied`, `reoffer-not-applied`, a failed `routing drill`, `created-key-missing`, `login-credential-not-active`. |
| 2 | Usage error or invalid input: `unknown-option`, `unknown-command`, `invalid-json`, `invalid-path`, `body-ambiguous`, `body-too-large`, `use-accept`, `archive-reason-required`, `token-in-content`, `login-credential-outranked`, `reason-required`, `page-too-large`; Studio 400 or 422, such as `unknown-area`, `unknown-kind`, `state-not-in-kind`, `remote-resource`. |
| 3 | Local credential refusal before any request: the [refusals table](#refusals) (`token-file-*`, `token-environment-*`, `token-argument-refused`, `token-requires-https`, `origin-mismatch`, `signer-unavailable`). |
| 4 | Forbidden: Studio 403 without a more specific code. |
| 5 | Not found: Studio 404, a missing card, `unknown-card`, `unknown-project`. |
| 6 | Conflict: Studio 409, 412 or 428 without a more specific code, including `attention-held`, `stale-card-revision`, `archive-needs-owner`, `revision-conflict`, `card-running` (`route`, `prompt append`), `target-changed` (`routing undo`), `stale-revision`, and `slug-taken`. Also `task-index-warming` when the index stays cold, `top-refused` when a card fails the lane or run check, and `lane-changed` when a guarded move's source lane changes. |
| 7 | `accept-refused`: the card stays with the Owner (red, missing or disputed evidence, or an open decision). |
| 8 | `preflight-blocked`: the restart or deploy preflight names blockers. |
| 9 | `watcher-active`: another watcher holds the lock or lease. |
| 10 | `studio-unreachable`. |
| 11 | `batch-isolation-active`: the card is a member of a batch under isolation. |
| 12 | `approval-required`: an operation at level `click` or `second-factor` waits for the Owner; the first stderr line is its confirmation link. Also a lapsed or cancelled approval under `--wait`. |
| 13 | `sign-in-denied`: the Owner denied the `login`, or its session ended before collection. |
| 14 | `sign-in-expired`: the `login` code expired or was already used. |
| 15 | Studio answered 401: the session ended, or the token was revoked or expired. Run `studio-op login` or replace the token. |
| 16 | `move` to Ready observed a brief-check hold in `1-preparation` and reported its findings. |
| 20 | Watch woke on `escalation.opened`. |
| 21 | Watch woke on `human-review.ready`. |
| 22 | Watch woke on `decision-card.opened`. |
| 23 | Watch woke on `backend.stalled`, `progress.idle-with-ready` or `gate-host.unreachable`. |
| 24 | Watch woke on `batch.red`, `batch.isolating`, `batch.running-without-gate` or `batch.record-unreadable`. |
| 25 | Watch woke on `push.pending-overdue` or `push.blocked`. |
| 26 | Watch woke on `quota.exhausted` or `quota.fallback-active`. |
| 27 | Watch woke on `stream.gap`: events were lost; read triage and capacity. |
| 28 | The watcher lease is lost: taken over, refused (401, 403), or not renewable after the heartbeat retries. Both watch modes. |
| 29 | Watch woke on an event type this release does not know. |
| 130 | `watch --decisions` was interrupted (SIGINT or SIGTERM). The continuous `watch` exits 0 instead. |

The watch codes 20 to 29 and 130 come from `watch --decisions`; the
continuous `watch` only uses 0, 9, 28 and the request codes above.

A reader that stops early, for example `studio-op ... | head`, closes the
pipe; the next write to stdout or stderr then answers EPIPE. `studio-op`
swallows that one error instead of crashing with a stack trace, but the
closed pipe never changes the exit code above: a command that was going to
fail still exits with its failing code even when the write of its own
refusal hits the closed pipe.

## Known gaps

- Clear an orphaned integration conflict reservation. AGT-4700 and AGT-4701 cover server recovery and report remaining holds through integration health.
- Re-drive a passed review after an integration environment failure. Use **Retry integration** on the card.
- Quarantine cached gate results for one SHA. Move the matching cache entries aside on the gate host before re-driving.
- Inspect and clear stale server ref locks on demand. The fetch path already clears stale, unowned locks automatically (AGT-3337).
- Evict a torn dependency-cache entry on the affected review host. If needed, reinstall the dependencies in the held workspace with `npm ci`.
- Integrate one retained delivery manually with the usual Git approval, excluding `results/` and `logs/` and inspecting the resulting diff.
- Publish a retained worktree to a salvage ref after a failed salvage push. Send a round on the same card after the provider recovers so the runner can resume it.
- Restart the Review and Coding services for one host. Use the host drain and service runbook when a restart is required (AGT-3948, AGT-4373).
- Upgrade provider CLIs on one host. Use **Update CLIs** on the physical host row (AGT-2778).
- Recover a missing `.metadata/concept-workbench.json`. Check the concept promotion refusal and use the concept delivery flow to produce the reviewed Dossier record.
- Start a candidate image against copy-on-write production data. Run the installed release startup preflight (AGT-4239).
- Wait for integration to become idle before a restart. Read the restart preflight and batch triage before acting.
- Rerun a lost report review for a research card (AGT-4144, AGT-4159).
- Taper capacity in stages near the end of a quota window (operator example from November 2026: about 86 %, 92 % and 97 %).
- Retry integrations sequentially with a long wait. Call the integration retry endpoint once per card and wait for each result.
- Count identical gate failure reasons across cards to detect a red integration branch. Compare the failed tests in the aspect and gate reports.
- List fallback gate runs and slot holders, and cancel one fallback run.
- List Auto Review cards with neither a pending attempt nor batch membership. Compare the Auto Review queue with batch triage.
- Rank flaky tests across batches. Compare failure records from batches with disjoint members (AGT-3527).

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
