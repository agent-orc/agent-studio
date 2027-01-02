# Changelog

All notable changes to this project will be documented in this file.

The format is based on
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project
uses semantic versioning for tagged releases.

The current development version is declared in [`VERSION`](VERSION), the
repository's single version source. It has not been published as a tagged
release yet.

Sections up to 0.9.5 are written by hand and stay as history. From the next
release on, a release's section is generated from its release record with
`scripts/release/changelog-section.sh` (AGT-4788); edit release notes in the
Studio, not in the generated sections.

## [Unreleased]

### Security

- A run reads the web only when its card allows it (AGT-5655). Claude coding runs could use `WebSearch` and `WebFetch` whatever the card said; now they start without them unless `allowWebAccess` is set, and a launch with unexpected tool flags is refused. A research card with web access can write only its results folder, for Claude and Codex alike. A coding card with web access still works, and its page and run record say "This run may read the web and change files." The run record stores the level. **Behaviour change:** on an updated runner the card decides web search for Codex in Studio claims, no longer `RUNNER_CODEX_WEB_TASKS`. The rules apply on a host after its runner is updated; until then a research card with web access waits in Ready with the version the runner needs. See `docs/system/domains/cli.md`.
- Creating or widening access needs a fresh second factor of the Owner: API and service account tokens, role bindings, group members, operator agent sessions, users, invitations, password resets, runner enrollment codes and runner credentials. Studio asks in place and keeps the entries of the form. Taking access away, and the kill switch, need none. A script that creates access confirms with `POST /api/auth/step-up` first. See `docs/operations/security/overview.md` (AGT-5465).
- Settings > Access > Confirmation levels lists every operator operation in its group (cards, deploy and hosts, gates, models and routing, access, secrets and data) with a plain label, one line, its default, its last change and a free, click or second-factor switch. One save asks for one second factor for all changes. Waiting requests can be selected and confirmed or denied together with one second factor; a request at second-factor asks for it when you confirm. The API tokens section creates a token, explains each role in one line, and shows a studio-op setup line that reads the token from standard input instead of a shell argument.
- Operators get into Studio with an API token, a role and its rights (Owner decision 06.12.2026). An operator token, or the optional terminal session, runs every catalogued operation its role allows; the Owner's confirmation level per operation decides what waits: `free` runs at once, `click` waits for a click in Studio, `second-factor` waits for a confirmation with a second factor. Card work, routing, green acceptance, archives, gate reruns, host drain and resume, service restarts and gate-verified stage deploys are free by default; overrides, the archive of unintegrated delivery and production promotion wait for a click; secrets, keys, access, exposure, deletion, history rewrite, gate bypass, enrollment, grants and changing a level need a second factor. The Owner reads and changes levels through `/api/auth/iam/operator-confirmation-levels` (a change needs a fresh step-up). A waiting request answers its level, the switch and a confirmation link, which `studio-op` prints at once; `--wait` repeats the request after the approval, and `studio-op auth status` names the role and the levels. Override batches accept tokens. The kill switch now also revokes every operator token. Standing grants and elevated classes keep working until removed but no longer gate free operations. Deploy note: existing operator tokens keep their role and need no change; record this change in the deploy record of the release that ships it. See `docs/operations/security/overview.md` (AGT-4747).
- Settings > Credentials also works on an installation without a Task Server: it lists the GitHub App, covered repositories, host keys and tokens, the secret store's items, service identities, and the logins and Git access hosts report. Metadata only.
- Settings > GitHub connects one GitHub App in the browser: registration, installation and an OAuth check that the installation is really yours. Coding, review and integration then get one-hour tokens for one repository each, so nobody copies a personal access token. Review hosts only ever get read tokens; the private key stays in the secret provider and no workload can resolve it. See `docs/operations/setup/github-app.md`.
- A local Studio whose hosts reach it through SSH tunnels can give the browser path its own port (`OPERATOR_PORT`). Routes that decide who may reach which repository or secret then answer only there, and they refuse a page from another origin on every port.

### Fixed

- Words that contain `sk-`, such as `task-class-routing`, stay readable in review evidence, orchestrator prompts, model selection receipts and the backend log, and no longer add a note about a hidden secret. The backend log now also hides short `sk-proj-` and `sk-svcacct-` keys. Texts stored before stay as they are (AGT-5682).
- A full check of develop survives a slow or failed answer of Studio. The runner tries to renew its grant and its run custody again while they are valid, and ends the run at once only when Studio refuses. An interrupted run with suites in shards now also delivers the results of its finished commands. See `docs/system/contracts/post-merge-api.md` (AGT-5677).
- A Ready card says so when none of its runners may work in its project, for example "hosting-01-coding is not allowed to work in Schulatlas. The Owner can add the project on the runner's access page." Before, the card waited without a reason. The Owner gets a link on the card that opens the Projects section of that runner; everybody else reads who can change it. The same sentence stands in the card's waiting reason, in the queue entry and in the `causes=` field of `remote-ready-starvation`, and it leaves the card with the next board refresh after the project was added (AGT-5675).
- A large deploy no longer removes a quick change that is live. A Staging release waits until it contains every live quick change, a Production release is refused with the missing cards, and `studio-deploy` stops before it changes a container. Going back to an earlier version stays possible. See `docs/operations/quick-changes.md` (AGT-5568).
- A new Studio version that is healthy but stops the work no longer stays live. `studio-deploy` runs a list of checks before the switch, repeats it for 30 minutes after it, and goes back when the same check fails twice in a row. A failure that the old version has too sets a hold, which stops further switches and host updates until an operator removes it. Hosts follow only after the watch. Owner steps for the test project and the load samples: `docs/operations/setup/studio-deploy.md` (AGT-5534).
- A power cut or restart during a Studio switch no longer needs a manual repair. `studio-deploy-switch@<attempt>.service` switches a prepared version and writes each phase to the disk, and `studio-deploy-resume.service` takes an unfinished switch back at the next start of the server. During the wait for a quiet moment new integration work stays closed, and `POST /api/operator/deploy/integration-switch-window` accepts `{"open": true}` to open it again. Installation steps: `docs/operations/setup/studio-deploy.md` (AGT-5533).
- A Ready card that gets another model or provider no longer keeps the refusal of the old one, so the board stops naming a reason that no longer applies. This covers the model, provider and route edits, quota distribution moves and project model migrations. Refusals for other reasons, such as a full disk, stay (AGT-5515).
- A browser tab that was open before a new version can still open every page. `studio-deploy` keeps the files of the last two versions for up to seven days, also after a way back. An installed stack without the `/srv/retained` mount needs one Owner step, described in `docs/operations/setup/studio-deploy.md` (AGT-5501).
- `studio-op` works in Git Bash and with large request bodies. `put` and `post` read the JSON body from `--body-file FILE` or from stdin with `-`, so an 8 KB or larger brief no longer has to fit on the command line; the body is checked as JSON before anything is sent. An API path may be written without its leading slash (`studio-op get api/clients`), and a path Git Bash converted to `C:/Program Files/Git/api/...` is restored, or refused with a message that names Git Bash and `MSYS_NO_PATHCONV=1`. With `--json`, every command, `--version` and the help write exactly one JSON document to stdout; a refusal no longer adds a compact copy of the answer on stderr, which made `create FILE --json` look like two documents and led to a duplicate card. `studio-op agent` refuses arguments instead of ignoring them (AGT-4783).
- `studio-op top` now puts cards first in Ready even when they are already there, and it reads the order back. It exits 1 with `top-not-applied` and the real positions if the cards are not first. A move with `targetIndex`, `move-to-top` and the lane reorder now find a card by its key as well as its id. Before, a move addressed by key moved the card but left it at its old position without an error. `studio-op ready` lists the order the remote claim uses, from the new `GET /api/tasks/ready-queue` (AGT-4775).
- A concept card run on a Remote runner now gets its Dossier placement record, concept review and sight-review marker, so `promote-concept` works without hand-written metadata or the ReviewDecisionOrchestrator setting. Concept delivery has one contract: the reviewed task-branch merge, preceded by a placement check that refuses anything besides one `docs/<slug>/` Dossier. A refused delivery is escalated with `Dossier placement failed: ...`, and an integrated but incomplete one parks with `Concept review failed: ...`, instead of `Error.` (AGT-3696).
- A concept review whose changes stay inside one `docs/<topic>/` Dossier plans only the `concept-fit` aspect: no `npm ci`, build, test or lint, and the grade lists `build-tests` as skipped with the reason. A missing lockfile, an empty dependency tree or a red integration branch no longer blocks a Dossier, and the review no longer pays the install and test time (AGT-3698).
- **Accept** on a Human review card is available without opening the git pane. The button waited for commit provenance, which a hidden git pane never requests since the 2026-11-05 lazy-loading change, so it stayed on "Checking git status" (AGT-3625).
- **Create a project** opens again on a running installation. Opening the dialog reloaded the execution host list, which re-ran the dialog's open step on every load; the page looped and the dialog never appeared (AGT-3625).
- A card integrated through a curated mapping reads `released: true` once the mapped integration commit is on `main`; the answer was taken from the source commit, which never reaches `main`. The delivery-claim sweep no longer reports a card whose containment status is `integrated` as `unintegrated-delivery` when one of its commit lines misses containment (a second commit of a curated-mapped attempt, or a repository-key mismatch) (AGT-3097).
- The runner's slot attempt id is the lease's attempt id, so no consumer of the slot can drift from the attempt the server fenced; on the legacy runner plane it was the lease id (AGT-2985).
- Integration lookups read the Git origin from one process-wide store that the Git state index refreshes, and post-processing one Auto Review card classifies only that card; `board/integration-status` no longer spawns one `git config` per single-card lookup (about 140 per minute measured on Stable) (AGT-3083).
- `/api/admin/git-telemetry` counts every call and spawn of a busy label in the window; it understated `board/integration-status` by 3.3 to 4.9 times because counts came from a 2,000-sample cap. `percentileSampleCount` names the sample behind p50/p95 (AGT-3083).
- On a fresh runner host the project delivery preflight makes a full clone; its `--no-checkout` clone made the first claim of every project fail environment preparation three times with "Stable checkout has local changes" (AGT-2985).
- The delivery-claim answer agrees with git for cards integrated through their current review result: such a card now reads `integrated-delivery` with its commits on the integration branch and the release answered against `main`, instead of `unintegrated-delivery` with `released: null`; reconcile clears a stale `next-attempt` placeholder on them (AGT-2817).

### Added

- Studio shows for each project with quick changes how sure it is that the live version has no fault the full check would find: in the deploy area and on the phone page Operations. The figure comes from the open changes and from how often a change had such a fault in the last 60 days. A quick change waits when the figure would fall below the hold line (90 percent), and below the goal (95 percent) the full check of the project gets the next free place. The Owner sets both values per project. See `docs/operations/quick-changes.md`.
- A quick change of the Studio interface goes live in the running Studio a few seconds after its green short check, without a restart (AGT-5570). The program `studio-quick` on the Studio host switches between folders, checks the result through the public address and sets the old interface again after a wrong answer. A red test result takes the change back. The live state shows both commits while the interface and the server differ. Owner step: `docs/operations/setup/studio-deploy.md`, "Install the program for quick changes".
- Listen to the state of the Studio on the phone (AGT-5594). Once a day the team writes an update of at most four chapters and a second episode with the most important questions. A bar above the menu plays them while you change pages, and a question is answered with a tap. The sound is off by default: the Owner switches on "Daily update to listen to" per project, because the script goes to Google. It counts against the monthly limit of the morning round.
- Ask the whole team on the start page of the morning round (AGT-5551). The chief of staff gives a short answer from today's round. When a colleague knows more, "Ask <name>" asks that colleague with one tap, two colleagues at most for each question. Without an active chief of staff the question goes to the Studio chat, and the page says so.
- After each new version of Studio, each way back and each version that waits for the Owner, the deploy service sends one short message in plain words: what is new, how long Studio was away and whether something is to do (AGT-5539). It appears under Activity and, once the Owner has named a chat, goes there too, also while Studio is down. The outage watch pauses its alarm for a planned switch, for at most 10 minutes. Owner step: `docs/operations/setup/studio-outage-watch.md`. Operator step: install the scripts and `studio-deploy-messages.timer` as in `docs/operations/setup/studio-deploy.md`.
- The runner hosts follow a new Studio version by themselves, one after the other, and no longer hold the server. `studio-deploy-hosts.timer` closes each host, waits until it is idle, installs the version and opens the host after 15 minutes without a restart and a report of the exact commit. A host that is busy for 7 hours or sleeps stays closed and is updated before it takes work again. A failed update puts the last release back and stops the rollout. The next switch is refused while a working host would be two versions behind. Owner steps for an existing installation: `docs/operations/setup/studio-deploy.md`, "Add the hosts to an existing installation" (AGT-5540).
- Ask a member of the morning round a question on its page (AGT-5546). The question goes to the project chat with that member as recipient, and the steps and the answer appear on the page as they arrive, with Stop, the chat's failure text, "Open in the chat" and a proposed handover. While another answer runs, the question waits in the chat's queue. The answer says whether it is proven, derived or unknown and names its sources; without a valid `studio-mark` block it says "Not marked".
- Settings > Google Gemini stores the one Gemini key of the workspace for the speech functions. The Owner saves, tests, replaces and removes it there, and it is never shown again. `POST /api/workspace/gemini/test` answers `ok`, `refused`, `quota` or `unreachable`. See `docs/operations/security/secret-provider.md` (AGT-5605).
- A prepared version names the changes that need the Owner: stored data, roles, sign-in and server setup, with the old and the new value. `prepared.json` lists them in `ownerFacts` and marks a new deploy service with `serviceUpdate`. Nothing is stopped. See `docs/operations/setup/studio-deploy.md`, "Owner facts" (AGT-5535).
- The server computes the figures of the morning round (AGT-5603). `GET /api/projects/{project}/morning-round/board` returns three key figures, a comparison and the chart data of all widgets for each of the six roles, and says in plain words what nobody measures. The Owner chooses the widgets of the overview and the report per role with `PUT .../board/{roleId}/choice`.
- The Studio web server can take the interface from the folder `web-live` below `STUDIO_DATA_DIR`. Switching its link `current` needs no restart, and without the link the interface comes from the image as before. A normal deploy removes the link, a way back restores it, and version folders older than seven days are removed. An installed stack needs one Owner step, described in `docs/operations/setup/studio-deploy.md` (AGT-5569).
- A small server change can go live without the full deploy. `studio-deploy --server-only --commit <sha40>` builds only the API image, starts it on a copy of the live data, starts the live version on the same copy to test the way back, and then replaces only the API container. The old version returns when the new one is not healthy within 240 seconds. Changes outside the server folders, package files and migrations are refused. The host tools and the sudo rules need one Owner step, described in `docs/operations/setup/studio-deploy.md` (AGT-5575).
- A project can release finished cards by itself after a green deploy (AGT-5469). The Owner switches it on in the project settings, next to the automatic acceptance, with a second factor; it is off by default. A finished card that other cards wait for through `releaseGate` is then released once production runs its current delivery and the full check of exactly that commit is green. Otherwise Needs you names the missing condition. A person can take the release back, and it stays back until a new delivery is live.
- A `nightly` test suite category in `.agent-studio/project.yml` (AGT-5506): these suites run only in the nightly run, after the routine suites and also when a routine test is red, and their failures get their own attribution and repair card. **Behaviour change:** a project definition with an unknown suite category is now invalid. Allowed are `base`, `routine`, `merge-window`, `nightly`, `release`, `machine-bound`, `guard`, `unit` and `e2e`.
- The nightly run now also executes the .NET tests that start real processes (AGT-5505): `Category=MachineBound` without `Measurement=true`, one nightly suite per test project with a 40-minute limit. Card checks and merge windows stay as they are; tests that measure durations stay manual.
- Ask for a second opinion in the chat: `Second opinion` on a team member's answer, `/second-opinion`, or `Ask with second opinion` in the composer. The giver named in the team file answers the same question without seeing the first answer, and the named dispute decider settles a split once. The chat states the number of turns and the estimated cost first, shows both answers with their outcome in one group, and records an owner override as a lesson. See `docs/concepts/orchestrator-chat.md`. (AGT-5103)
- Needs you shows every finished card whose missing release holds back other cards (AGT-5389). Each item names the waiting cards, how many the release frees and since when they wait, and a person with the right releases it there. A waiting card in Ready names the finished card and leads to its item.
- Team members hand a Studio chat conversation to a colleague (decision TM-D2 option A). A member proposes it in a fenced `studio-handover` block (`{to, reason, summary}`); Studio strips the block, checks the target through the recipient resolver (Active, covers the context, not the same member; a retired target is refused and its successor offered instead) and shows `Continue with @handle` with the reason. One click sends the new optional `handover: { "turnId" }` field, stores the handover on that user turn, renders the `conversation.handover` divider and lets the target answer and stay; the receiving member's first turn reads the summary and the last 8 turns. Members joined by a `hands-off-to` relation are listed first in the member prompt. An `@handle` typed by the person still switches at once (AGT-5102).
- The Orchestrator chat side sheet shows the artifacts the chat wrote next to the conversation (AGT-5168, decision E3 of 19 December 2026). Once the project has an artifact, `<cac-artifact-panel>` lists it with its versions beside the chat (tabs below 700 px), refreshes when a turn stores a version, renders each version as static HTML in the sandboxed frame without same-origin and network, and compares two versions side by side. An Alt+click on an element puts `Comment on <element> in <name>/v<N>: ` into the composer. A reply's metadata line shows the first text time. `coding-agent-chat` is pinned to 0.10.0.
- The Studio chat side sheet shows who answers before sending (TM-5, decisions TM-D1 and TM-D9 option A). The recipient chip above the composer reads `To @handle · reason` from `POST .../orchestrator-chat/recipient`, names a renamed member as `To @new · was @old` and a retired one in the warning tone; typing `@` completes the project's team members, with unavailable ones disabled and their reason; a member's answer carries its monogram, name and role. Picking a recipient in the chip or completing a mention sends the next message to it through the new optional `recipient` field of the send body (`{ "instanceId": null }` is the Studio chat). The preview now lists the covering `candidates` in every answer and the other members under `unavailable`. `coding-agent-chat` is pinned to 0.9.0, and the demo seed has an Active Quality lead, `@quinn-demo`, on Demo App (AGT-5099).
- The Studio chat takes images and text files (CH-11). Pick, paste or drop PNG, JPEG or WebP images up to 5 MB and UTF-8 text files up to 200 KB in the side sheet composer. Images are uploaded on Send through `POST /api/runner/{project}/orchestrator-chat/attachments`, reach a local Codex turn as `--image`, and show in the transcript after a reload. A text file becomes an explicit context chip with its token estimate and travels as a `chat-attachment` context reference. A refused file names the file, the reason and the allowed types or the limit; the route no longer accepts GIF or files over 5 MB. See `docs/concepts/orchestrator-chat.md` (AGT-5012).
- Studio chat queues messages sent while a turn runs (CH-6, decision CH-D6 option A). `.../orchestrator-chat/follow-ups` adds, lists, edits and removes queued messages per context, stored server-side so they survive a reload; when the running turn ends with `turn.finished` or `turn.stopped` the queue goes out as one next turn. `.../follow-ups/{id}/send-now` stops the running turn and starts one turn with its partial answer, its finished steps, the other queued messages and the new message. The side sheet's composer stays usable while a turn runs (`coding-agent-chat` 0.7.0): a message joins the queue, the queue shows in the composer with Send now, Edit and Remove and below the conversation, and the sheet follows each turn the queue starts. The list answer names the context's running turn (`runningTurnId`), so a reloaded page follows it too. See `docs/concepts/orchestrator-chat.md` (AGT-5007).
- The Studio chat side sheet shows a turn while it runs (CH-3, decisions CH-D1 and CH-D7 option A): it sends through the streamed turns route, renders each step as a live row and the answer text as it arrives, offers Stop (button or Esc) and keeps a "Stopped" marker with the partial answer. A dropped hub connection recovers through the turn's replay route without duplicate rows. `coding-agent-chat` is pinned to 0.5.1, so turn rows show the stored model, tokens and cost; the two install-time patch scripts and the `postinstall` entry are gone. See `docs/concepts/orchestrator-chat.md` (AGT-5005).
- Studio chat turns can stream and stop (CH-1, decision CH-D1 option A). `POST /api/runner/{contextKey}/orchestrator-chat/turns` answers 202 with a turn id while the Codex one-shot runs; its JSON items arrive as `step.started`, `step.completed` and `text.completed` events on the project's TaskHub group (`orchestratorChatTurnEvent`), end with `turn.finished`, `turn.stopped` or `turn.failed`, and replay from `.../turns/{turnId}/events?after={seq}`. `.../turns/{turnId}/stop` kills the CLI process tree and stores the answer text seen so far. Steps and status stay in memory; stored turns are unchanged, and the synchronous chat POST still works. See `docs/concepts/orchestrator-chat.md` (AGT-5004).
- Dossiers are now **Documents** in the Studio navigation, the list page and its filters, and every document shows its kind: Plan, Decision, Research, Guide or Story. Each kind keeps its own state names, each state belongs to one of the columns Draft, Proposed, In delivery, Current and Archived, and the labels come from one map in the backend. The list and the document page show the stored state in English, the owner team member, and a `check` badge with the reason where the cards, decisions and review suggest another state. The document page sets the state by hand with a reason that lands in `lifecycleHistory`; `POST /api/projects/{project}/workbenches/{id}/state`, `PUT .../kind` and `PUT .../people` are the write routes. All 113 repository documents carry a kind and a state; five moved by the per-kind rules. See `docs/operations/README.md` (AGT-4766).
- The Wiki shows each page's kind (plan, decision, research, guide, story), owner team member and product state on the page header, in the tree and in folder lists, and filters the tree by kind, owner and product state; a page changed on develop after its release says so. Kind, owner and contributors live in the page's `.meta.json` sidecar or the Dossier's `workbench.json`, and pages without them take the folder rules of `docs/app/wiki-page-rules.json` (AGT-4786).
- Feature documentation is one Guide per area (Owner decision E18, AGT-4789): `docs/areas/<area-id>/guide.md` for the nine areas execution and runner, delivery chain, gates and review, observation, task and board UI, Dossiers and documentation, websites, retention and token economy. Each Guide says what the product does today, where it is in the Studio, the commands, limits and known gaps, and links its plans; it has kind Guide and the area team member as owner, and the Wiki shows its product state.
- The operator does four routine routing operations with `studio-op` alone, replacing the private `orch-tools` scripts: `studio-op route CLI MODEL LEVEL KEY...` pins the route of cards that are not running in one write (`PUT /api/tasks/{key}/route`, recorded on the card timeline as `route_changed` and in the operator log); `studio-op prompt append KEY... --file SECTION.md` appends a section once (`POST /api/tasks/{key}/prompt/append`); `studio-op routing set-step` sets the model of review steps per project, task category and step pattern at once and `studio-op routing undo` restores it (`/api/projects/{p}/step-routes`); `studio-op routing prefer claude --until <time|N%>` makes central model selection prefer one provider for new and waiting cards, with a keep list, and `--off` ends it. Running cards are never re-routed. Each operation has its own confirmation level, `free` by default. `routing set-step` no longer previews a review canary and takes no `--host`; the scoped route request preview is `studio-op route ... --dry-run --host HOST`. See `docs/operations/setup/studio-op.md#routing` (AGT-4746).
- Instructions (AGT-4787, Owner decision E17): everything agents read is one catalogue in the Studio. Workspace settings and the project rail call the prompts view **Instructions**; its landing lists every runtime prompt and override, skill, agent doc and team member charter with its owner team member, last change and the first release that contains it, filtered by type and owner. A prompt detail shows owner and history by release; skills, agent docs and charters open a read-only detail; the team member page lists the instructions a team member owns and the ones its runs read. Prompt owners live in the `owner` field of each `prompts/runtime/<name>.md.meta.json`, the others in `backend/Policies/instructions/instruction-owners.v1.json`; an application-wide override can record its own owner (`owner` on `PUT /api/admin/prompts/{name}`). New reads: `GET /api/admin/instructions`, `/api/admin/instructions/detail?id=` and `/api/admin/instructions/team-members/{teamMemberId}`; they never start Git, the history comes from a background refresh. See `docs/system/contracts/instructions.md`.
- Product state on instructions and release pages (AGT-4817): every repository instruction in the Instructions view, its detail and the team member page carries the AGT-4785 product state badge, and the catalogue filters by product state (live, released, changed on develop and not released, on develop). The detail says since when the revision runs: "Revision live on PROD since …", or "Previous revision live on PROD since …; Changed on develop since …, not released". The release page badges every changed document, guide and instruction. `GET /api/admin/instructions` items fill `productState` from one batched product state read and the catalogue adds `productStates` (source project and availability).
- Release pages (AGT-4788, Owner decision E18): Project > Release pages lists every release. A release's page shows where it is current and since when, its cards grouped by plan with their release notes, and the documents, guides, current states, instructions and team member revisions that changed since the previous release, each linked to its Studio page. The notes view shows the CHANGELOG.md section generated from the same data, and the Changelog view shows CHANGELOG.md. `scripts/release/changelog-section.sh` writes a generated section into CHANGELOG.md, and the develop-to-main train keeps one with its evidence. Routes `GET /api/projects/{project}/deploy/release-pages[/{version}[/changelog]]` and `GET /api/projects/{project}/deploy/changelog`.
- Brief check before Ready (AGT-4727): when a card enters Ready, one model call checks its summary and brief against the checklist of the card-writing guide. Findings return the card to Preparation and show on the card with the checklist item, the quoted text and a proposed change; a failed or slow check (five minutes) lets the card run and records `brief-check-unavailable`. An unchanged brief is not checked twice, cards from system templates are exempt, and an owner or operator can choose "Run anyway" or "Skip check" on the card. The model is a project setting (default Codex `gpt-6.2-sol`, thinking medium) shown in project settings; each call is in the call ledgers as `brief-check` with the card key. `POST /api/projects/{projectName}/brief-check/evaluate` checks a brief without a card. `BriefCheck:Enabled=false` turns the check off on a host. See `docs/system/contracts/brief-check.md`.
- One card-writing guide for every card author (AGT-4726): concept and planning runs, team member proposals and the task spawner receive the same versioned rule block, a project can append its own part in `.agent-studio/prompt-rules/card-writing-guide.md`, and the create dialog shows it under "How to write a card". `GET /api/projects/{projectName}/card-writing-guide` returns the effective text with version and hash. Cards the platform writes itself now carry a summary and the sections Goal, Why, Do, Not in this card and Acceptance.
- A `base` test suite category in `.agent-studio/project.yml`: every merge-window run executes it, and a window whose paths map to no area (a docs-only merge, for example) runs the base suite alone instead of every routine suite. Test project directories and shared .NET libraries now select their own routine suites. A repository-wide build input (`global.json`, `Directory.Build.*`, `Directory.Packages.props`, `NuGet.config`, a solution file, `.agent-studio/`), an area whose suite the project does not configure, and a project whose suite ids the area map does not name still select every routine suite, so a base suite never hides a code change from the window. Agent Studio's base suite is a backend smoke selection, a frontend unit smoke selection and one end-to-end start of the product (AGT-3966).
- `delivery.deployAfterGreenWindow: true` lets a green merge-window run release the integration tip to Staging through the integration release (AGT-3966).
- A project on `fast` or `balanced` whose develop moved without a post-merge run reported in six hours shows "Post-merge runs missing" on its settings page and Operations view and in Needs you (`post-merge.missing`). The item clears when a run reports. The coding daemon's host scheduler (AGT-3967) discovers every such project and runs its post-merge checks; hand-installed timers remain a fallback (`docs/operations/setup/linux-runner-host.md`) (AGT-3965).
- `balanced` makes the merge-window run execute every routine suite; `fast` keeps the affected selection (AGT-3965).
- A ReviewInfra successor reuses the build, test and lint results that passed in the failed attempt when the Result-SHA, command line and toolchain are unchanged, and executes only what failed or did not run; aspects run again, and the grade and card review projection cite `verify result reused from attempt <id> (<age>)` (AGT-2841).
- Legacy-plane completion contract test: claim over `/api/runner/claim`, the production slot, continuation evidence and completion request, accepted by `POST /api/runner/completion`; it fails on the 0.9.3 runner code (AGT-2985).
- The deployment regression scenario runs the coding attempt on both runner planes: a new smoke step boots the backend monolith, a second real runner and a smart-HTTP fixture repository for the legacy plane the fleet uses (AGT-2985).
- `agent-runner-deploy` waits up to ten minutes after a promotion for an accepted completion and otherwise prints the rollback command; `agent-runner-deploy verify-completions` reruns the check (AGT-2985).
- The six members of a project can write their morning report by themselves (AGT-5544). The Owner switches the round on per project, chooses working days or all days and a start at 06:00, 07:00 or 08:00, and can start it again; it is off by default. Every text is checked before it is stored, and a missing text has a stored reason. AGT-5774 charges reports and objections to weekly member tokens and keeps weekly session slots available. Each report follows a shared skill and one of its role, which a project can replace with `.agents/skills/<name>/SKILL.md`. See `docs/system/contracts/filesystem.md`.
- The morning round has a page "Schedule and skills" for the Owner (AGT-5610), at `#/apps/morning-round/setup` and from the card "Team" in the general settings of a project. It holds the schedule, the tokens of the day, the run of today with "Write again" per member, the skills behind the reports, the widgets of each member, and earlier runs. A suggestion for a skill or a widget becomes a card in the backlog.

### Changed

- **Behaviour change in the chat queue (AGT-5546).** Queued messages to different chosen members no longer become one turn that only the last member answers. Each member gets its own turn, in the order of the queue. "Send now" takes the chosen message with those to the same member; the others stay queued.
- Chat turns run in an open CLI session per conversation: Claude Code, Codex and agy keep their process between turns, so a second turn sends only the new message and its text streams at once. Enter on a running turn hands the message into it when the CLI can steer, Tab queues it, and Stop interrupts the turn while the process stays open. Each queued or steered message shows its delivery state. Runner chat turns use sessions too. A turn that gets no session runs one process as before, and `Orchestrator:ChatSessionRuntime: off` keeps every turn one-shot (CodingAgentRunner 0.9.0, AGT-5167).
- **Behaviour change for projects that release through the integration release (AGT-3891).** A green merge-window run no longer releases the tip to Staging unless project.yml sets `delivery.deployAfterGreenWindow: true`; a window now runs only the base suite and the affected routine suites. A green nightly run or a card verification on the tip still releases it (AGT-3966).
- **Behaviour change for every project without a stored testing setting.** One setting, `testing.strategy`, now places the tests: `fast` (the default), `balanced` or `strict`. A project without a stored value resolves to `fast`. It runs build and affected tests per card, integrates right after the review passed, and then relies on the post-merge merge-window and nightly runs, plus the release full suite before Production. Before this release such a project ran pre-merge with the full suite. In post-merge mode the pre-merge batch gate is off, and a release candidate for a required `delivery.fullSuite` must be the green post-merge tip. Choose `strict` on the project settings page to keep the earlier behaviour exactly. The model review aspects still run before integration in every strategy (AGT-3965).
- `testing.perCard` and `testing.mode` are derived from the strategy and stay readable through the API for one release. `PUT /api/projects/{name}/testing` accepts only `{"strategy": "fast" | "balanced" | "strict"}` and refuses a body with only the old fields (AGT-3965).
- Short gates no longer queue behind hour-long ones. With several remote gate slots, one slot serves projects whose recent gates are short, a short gate may take any free slot, and a long gate may use the short slot after 45 minutes of waiting. The Pipeline page shows which slot runs what and why a gate waits (AGT-3423).
- A failed merge gate is classified (environment, product, integration branch, undecidable) and routed by the orchestrator: environment failures replay, product failures get one fix round, a fingerprint shared by two cards opens one cause card, and only undecidable failures park for a person (AGT-3009).

## [0.9.5] - 2026-10-04

Catch-up release after the operations week: 189 commits on develop since 0.9.4
(27 September), 43 cards completed through the work-package gates. The token
ledger prices GPT-6 Sol again, the Stable catalogue moves to TokenEconomy 0.3.5.

### Added

- Agent Studio consumes TokenEconomy 0.3.5: registry entries, CLI floors, provider-rejection fallbacks and migration proposals for claude-opus-5-5, gpt-6-sol and gpt-6-luna; the ledger prices GPT-6 Sol and Luna runs (AGT-2892).
- Installer: one executable for Windows and Linux that installs Agent Studio on Docker or as native services (AGT-2738).
- Operations Server backchannel beside the Task Server (AGT-2907).
- Decision cards: kind 'decision' with structured options, decide and reopen API and computed blocking (AGT-2927); badge with decider, project header count and card detail with options (AGT-2928).
- Review concerns get one automatic fix round; every run records who triggered it and why (AGT-2887).
- Escalation view: parked operator session with legible contrast and an on-demand excerpt of the run's model and prompt (AGT-2902).
- Connector security for a remotely attached Studio: Credential Manager, Origin and CSRF checks (AGT-2984).
- Flaky quarantine with expiry, and guard tests as the first gate step (AGT-2918).
- Run budget per card: adaptive run timeout and continuation instead of 90-minute timeout escalations (AGT-2998).
- Diagnosis contract: every gate and review failure is classified by experiment before it charges a card (AGT-2916).
- Credential registry and effective-source monitoring (AGT-2971), deployment secret transport and WireGuard renewal (AGT-2977), installation upgrade and rollback ownership (AGT-2947), connectivity manifest with a single link owner (AGT-2945), one-box profile (AGT-2942).
- Work is routed to capable host classes with bounded admission (AGT-2939).
- Workspace usage projection and shared usage chips (AGT-2960, AGT-2961).

### Changed

- Integrated-only human review: admission guard, accept confirmation, guarded archive, self-healing integration (AGT-2920).
- The card's Result summarises the task, not the last round (AGT-2880).
- Remote stop requests are durable and attempt scoped (AGT-2935); review settlement continuation is persisted before acknowledgement (AGT-2936).
- Operator workstations use the runner-host contract (AGT-2940).
- Gate economics: review reuse and impact selection shorten the full-suite merge gate (AGT-2997); the per-project delivery queue no longer waits behind agent rounds and one gate slot (AGT-2994).
- Deterministic bounce rail for the first recoverable conflict-skipped round (AGT-2919).
- Bounded task core served from the index (AGT-2953); persistent recovery overlays removed from task navigation (AGT-2959).
- Link migration: the running forward is adopted and AgentRunner-TunnelKeeper retired after the seven-day soak (AGT-2764); tunnel loss and fenced recovery rehearsed for coding and review (AGT-2937).
- Documentation drift audit: every page under docs/system and docs/operations verified against the current code (AGT-3004); Dossier review round 2 synthesised into AGT-W53 (AGT-2900).

### Fixed

- Merge gate on Windows: cmd.exe no longer destroys the quoted dotnet test logger arguments (AGT-2912).
- An oversized result upload (HTTP 413) no longer discards a finished remote delivery (AGT-2915).
- Frontend unit suite is green on a de-DE Windows workstation (AGT-2980); the red side-sheet pin spec baseline on develop (AGT-3007).
- The card gate renders the scenario Compose stack so overlay drift is caught before the promotion train (AGT-2981); the train's scenario smoke tolerates a loaded runner host (AGT-2982).
- Review lane silent for 24 h: library-v1 plans no longer require toolchain capabilities the executor never registers (AGT-2987).
- Test-suite audit: time bombs, clock dependencies, line-ending and platform assumptions removed from the test suites (AGT-3003).
- Acceptance-rail correctness findings from the Quality Studio review (AGT-2990).
- Security hygiene wave: vulnerable runtime dependencies, secret-scan baseline, bounded whole-file reads (AGT-2991).
- Stable hotfixes from 4 October, merged back from main (88bee6805..c076d2da9): backend build and test gates run only on the remote Linux worker and fail closed without it; integration status reads each Git origin once per projection instead of once per card (180 to 2-13 Git spawns per index run); deployment smoke budgets the worker cleanup before run.completed; board review reads no longer depend on authority persistence.

## [0.9.4] - 2026-09-27

Hotfix release. With 0.9.3 the production runner's every completion was
rejected with `Session continuation evidence does not match the fenced
attempt.` (14 of 14 completions between 13:20 and 15:06 UTC), because the
runner named the lease id in the continuation ledger entry while the
completion request carries the lease's attempt id; on the legacy runner
plane, which the fleet uses, the two differ. The runner now records the
lease's attempt id (`SessionContinuationEvidence.FencedAttemptId`), covered
by unit tests for the legacy and v1 planes. The runner host was rolled back
to the 0.9.2 build in the meantime.

## [0.9.3] - 2026-09-27

Second throughput release of the operations weekend: 63 commits on develop since
0.9.2, all merged through the work-package gates on the Windows gate host.

### Added

- Agent Studio is Docker-deployable: one Compose file runs the complete product from published images, with backup, restore and a source-built path (AGT-2736).
- Single-host Task Server rehearsal: control plane in Docker on the runner host, Runner credentials fenced from Studio routes, operations runbook and coordinated backup (AGT-2737).
- Integration dead ends get an exit: a continuation extends the task with the conflict context instead of parking it (AGT-2909).
- Bounded session continuation for mechanical rebase rounds with a durable per-generation token ledger (AGT-2921).
- Per-SHA gate cache: the gate verdict is bound to the tested tree and an unchanged re-run is skipped (AGT-2923).
- Claimable gate step: GateSubject, GateAttempt, lease and fenced report for the build and test gate (AGT-2925).
- The Task Server steering boundary is enforced for continuation, stop and report paths (AGT-2933).
- Quota fallback picks the comparable model from the Token Economy catalogue for every Claude call (AGT-2889).
- Stable task-switch baseline correlated for the immediate task switching Dossier (AGT-2952); the Dossier is registered in the North star map (AGT-2958).

### Changed

- Runs no longer stop with NeedsInput to request approvals that the pipeline grants after delivery (AGT-2931).
- Frontend unit tests run with a pinned en-US locale so the suite is deterministic on every workstation; the merge gate on a de-DE host is green again (operator commit 4da36b4a7).
- New Dossier on develop: credentials and logins as a managed process (AGT-2968).

### Fixed

- Deployment regression scenario: the Compose overlay follows the bootstrap-generated secrets topology of AGT-2736 (injected scenario tokens, no published images), so the release contract test and the promotion train render the stack again.
- Preparation cache: an empty block is no longer published; an incomplete block is rejected and rebuilt (AGT-2891).
- Pickup no longer runs a card on claude-haiku-4-5 when the pinned Claude model is unknown to the installed CLI (AGT-2893).
- Prompt enrichment no longer appends Agent Studio instruction blocks to cards of other projects (AGT-2908).
- v1 plane: result finalization and lease release after the fenced completion carry the exact outbox authority instead of answering 409 (AGT-2967).
- Interactive chat turns no longer wait behind the coding slots; chat turns have priority and heavy turns account against coding capacity (AGT-2969).

## [0.9.2] - 2026-09-26

Throughput release from the 25 September operations day: 51 commits on develop
since 0.9.1, all merged through the work-package gates.

### Added

- Project Git view: resizable columns, a sweep bar inside its panel, a scrolling commit graph and commit details on the side (AGT-2886).
- Pipeline aspect steps show an honest concerns status, direct report access, parsed verdict markers and readable tables (AGT-2888).
- Oversized result artifacts no longer cost the delivery: code is delivered first, the artifact upload is bounded and a 413 is typed (AGT-2890).
- Execution Hosts shows and alarms when a runner host release lags the Stable release (AGT-2826).
- Deterministic test scoping: a diff-to-project mapping filters the gate suite without spending tokens (AGT-2924).
- Runner: a provider marked limited says why, until when and how to clear it; an operator-terminated CLI is reported as such (AGT-2873).

### Changed

- A card may only report delivered with proof: an integrated delivery or a named deliverable without code (AGT-2817).
- The six merged Dossiers are recorded as superseded and the rolling log as historical; they move to History (AGT-2922).
- New Dossiers on develop: Decision cards (AGT-2795), the Task Server as the bus between the engine and the daemons (AGT-2905), the deployment story from one box to many runners (AGT-2906), immediate task switching with a bounded core (AGT-2910), the header as a responsive usage cockpit (AGT-2913), the remote host integrates and the local Studio observes (AGT-2881), Dossier review round 2 for the active workbenches (AGT-2899).

### Fixed

- Merge gate: a torn preparation cache (missing .nupkg in the cache run directory) is classified as a gate environment failure and retried, not as a code failure (AGT-2901).
- LinkSupervisor: a dead client session that still holds the remote listener no longer makes the cleanup probe time out; the stale session is fenced and replaced (AGT-2911).
- integration/retry accepts a passed delivery whose review attempt passed on the delivery SHA (AGT-2914).
- Runner: post-completion result uploads on the v1 Task Server plane carry the exact outbox authority; without it the standalone Task Server answered 409 and the evidence artifact was lost (AGT-2890 follow-up, found by the deployment regression scenario in the 0.9.2 promotion gate).

## [0.9.1] - 2026-09-25

Hotfix release. Since 0.9.0 every work-package merge gate on a Windows operator
host failed with `MSB4177: Invalid property "console%3bverbosity"`, because the
composed `dotnet test` command with its quoted `--logger` arguments ran through
`cmd.exe /c` and lost its quoting. Platform gate commands on Windows now run
through Git Bash, as explicit build-profile commands already did (AGT-2912).

## [0.9.0] - 2026-09-25

Operations and integration release, 80 commits since 0.8.0. Integration
verdicts no longer read "pending" for a delivery whose earlier generation was
superseded (AGT-2871); a provider rejection of the requested model falls back
to the declared sibling instead of counting as a CLI crash (AGT-2874, routing
policy 2026-09-18); an integration that failed on the gate environment is
replayed with its passed review (AGT-2824); Codex usage no longer double-counts
cached input in costs and context (AGT-2882); a card that cannot be picked says
so where it claims to be queued (AGT-2818); lost detached workers are salvaged
with their context instead of quarantined (AGT-2870); result transfers survive
a Task Server restart (AGT-2869). The Dossier landscape was consolidated
(AGT-W14 North star rewritten, AGT-W57 to W60 created, round-2 reviews of the
delivery-chain, gates, observation, task-and-board-UI and governance clusters
merged). Entries below cover the cards that maintained this file; the full
list is in the promotion manifest.

### Fixed

- Auto Review wait classification now uses the restart-resume policy's
  integration ancestry decision, so a delivery merged by a later gate is
  reported as awaiting its completion transition instead of awaiting delivery
  integration (AGT-2860).
- Lost-worker recovery now retains the latest diagnostic stderr and system
  lines across long worker logs, so earlier crash evidence is not silently
  dropped after each 2,000 scanned lines (AGT-2870).
- Automatic timeout-salvage continuation now rolls back its prompt note and
  clean-context override when the card cannot be moved to Ready, so a refused
  continuation does not leave partial preparation on the task (AGT-2861).
- Worker resource envelope: the task ceiling is 512 per core of fair share
  (minimum 1024) instead of 128. `pids.max` counts threads, and a worker with a
  .NET test host hit the 307-task ceiling of a 12-core, 5-slot host; the
  runtime aborted with `PAL_SEHException` and the run was lost.
- Runner hosts no longer accumulate processes that outlive their run. Detached
  coding and review workers start with `MSBUILDDISABLENODEREUSE=1` and
  `DOTNET_CLI_USE_MSBUILD_SERVER=0` and shut the build servers down on teardown,
  worker teardown kills whatever is left in the worker cgroup and reports the
  count on the `worker-envelope` line, and daemon start moves processes no
  worker owns any more out of the unit cgroup (killing only aged strays of
  finished attempts) so cgroup delegation succeeds on a host that has run
  before instead of logging `applied=no` and running uncapped (AGT-2868).
- A result transfer that fails because the Task Server is restarting is now
  retried from the persisted runner slot instead of waiting for the next daemon
  restart. The Coding slot stays in phase `finalizing` with its retry
  bookkeeping and the delivery it already secured, the worktree and durable
  worker result are retained, the lease is not released, and the running
  daemon's poll loop re-drives the same idempotent startup-reconciliation step
  once `/api/system/about` answers again (15 s, 30 s, then every 60 s). Retries
  do not stop at the run timeout; outliving it only adds a journal line. The
  journal carries one line per retry with its reason and the final completion
  names the retry count (AGT-2869).
- A remote run whose heartbeat is older than the lease it was renewing, or a
  remote-routed Progress card whose job-folder replay has stopped, is projected
  as `remote-stale` with the last runner event named, instead of continuing to
  read as `remote-running`. An operator and the acceptance rail can now tell a
  phantom run from a live one (AGT-2869).

### Added

- Onboarding declares the kernel limits parallel test suites need:
  `/etc/sysctl.d/90-agent-runner.conf` sets `fs.inotify.max_user_instances` to
  1024 and `fs.inotify.max_user_watches` to 1048576, applies them, and verifies
  both before the systemd phase (AGT-2868).

## [0.8.0] - 2026-09-18

Operations release. Every detached coding and review worker on a Linux runner
host now runs in its own cgroup with a CPU and task ceiling derived from the
host's declared slot counts, so one runaway run can no longer saturate the
host for its siblings. The Update Service evaluates the preconditions of its
post-restart verification matrix in the preflight instead of discovering them
after the stack is down, and the `db-touch` sentinel follows the installed
update contract instead of a DevTools flag. Review gate coverage now includes
the runner and Task Server test projects.

### Added

- Per-worker resource envelope on Linux runner hosts: each detached coding and
  review worker runs in its own cgroup under the role unit (`Delegate=cpu pids`,
  `DelegateSubgroup=daemon`) with `cpu.max`, `cpu.weight` and `pids.max` derived
  from `RUNNER_HOST_CODING_SLOTS` and `RUNNER_HOST_REVIEW_SLOTS`; every run
  reports a `worker-envelope` line with CPU seconds and peak tasks, review
  admission clamps to the same budget, and onboarding writes the unit lines
  and peer slot counts (AGT-2866).
- Update Service preflight evaluates the preconditions of every post-restart
  verification step against the running instance and refuses with a named,
  actionable error when one cannot pass (AGT-2865).
- Review gate coverage: `runner.Tests` and `task-server.Tests` run as
  deterministic verify commands, so runner and Task Server races are caught in
  review instead of in the promotion gate (AGT-2864).

### Changed

- The `db-touch` sentinel (`POST /api/_internal/probe`) has its own gate,
  `UpdateService:ProbeEnabled`; unset, it is open exactly while
  `.metadata/stable-approved-tag` exists. `DevTools:UpdateStableEnabled` still
  opens it for compatibility but is no longer part of the contract (AGT-2865).
- `CliProcessReaperTests` runs in a non-parallel collection: it asserts the
  process-global reap total, which another collection reaping a live workspace
  could advance mid-test (AGT-2864).

### Fixed

- Remote review: deleting a settled review slot record is final. A heartbeat
  renewal whose persistence was scheduled after the terminal delete used to
  write the record back, leaving an orphan slot that the next daemon generation
  adopted and reported a second time (AGT-2864).
- `setup.Tests`: the join-token file expectation is normalised with
  `Path.GetFullPath` on every platform, so the Windows pre-develop gate no
  longer fails on a path separator (ef81146ae).

## [0.7.0] - 2026-09-17

Operations release, the third of the day, closing what the 0.6.0 rollout
showed. The Update Service probes the frontend the way users reach it and
reports a frontend-only failure as degraded instead of rolling the checkout
back underneath a running backend. A coding run that hits the run timeout with
a salvaged worktree gets one automatic finishing round instead of an
escalation. Review attempts record the release that graded them, adoption
after a daemon restart names a release mismatch, and the operator can drain
instead of adopt.

### Added

- Automatic continuation round after a run timeout with a salvage commit,
  bounded to one per delivery generation; escalations name the salvage ref
  (AGT-2861).
- Review attempt provenance: release id and worker binary in the grade and in
  the adoption log line; drain mode for the review daemon restart (AGT-2863).

### Fixed

- Update Service: the frontend probe tries localhost, 127.0.0.1 and ::1; a
  frontend-only verification failure after a successful backend restart ends
  the run as degraded with listener evidence instead of a rollback (AGT-2862).

### Added

- Review worker release provenance: every review attempt records the agent-host
  release and resolved binary path of the detached worker that produced its
  verdict. The daemon logs `worker-release` / `daemon-release` on adoption and
  one notice per adopted attempt running a superseded build, the grade file's
  *Immutable subject proof* block names both releases, and the card carries a
  `review_graded_by_superseded_release` timeline entry and the release pair on
  its review projection (AGT-2863).
- Opt-in review release drain:
  `agent-runner-deploy --restart-review-drain` drains Review before the
  unchanged promote step, and `RUNNER_REVIEW_RELEASE_DRAIN=1` makes an already
  restarted daemon hold claims until its adopted superseded attempts finish.
  Neither mode ever ends an adopted worker (AGT-2863).

## [0.6.0] - 2026-09-17

Operations release, cut on the day of 0.5.0 from what that rollout exposed.
The pre-develop gate now runs the backend test work package for backend-only
diffs and only the frontend package for frontend-only diffs, so a Windows-only
red test no longer reaches develop while frontend cards stop paying for the
whole backend suite. The update-service restart drill, the board conditional
read, task-key dedup and review-plane diagnostics tests are stable under suite
load. The acceptance rail reads the same integration truth as the card and no
longer refuses integrated cards in a loop. The review executor's torn-down-/tmp
classifier yields to a real test-run summary, cleans its own temp residue, and
the pilot preparation cache has a product-owned, bounded location. A task-server
restart no longer strands cards with a passed review. The activity view renders
agent events as events, the branch-sweep panel reclaims stale branches, and
gate-health alerting attributes branch defects to the branch instead of to
every card.

### Added

- Pre-develop gate work-package matrix: backend-only, frontend-only, mixed and
  docs-only diffs select the matching test commands; the selection is logged
  per gate run (AGT-2854).
- Stale-branch sweep: all-namespace classification, report and
  operator-confirmed reclamation with a project panel (AGT-2794).
- Activity view renders Claude tool_progress and agent events as events, with
  synced CLI docs and a runner-group DOM spec (AGT-2814).
- Branch-defect attribution and integration-branch gate-health alerting; the
  three largest components split with lowered baselines; one lint chain
  (AGT-2819).
- Automatic continuation after a task-server restart during the pre-develop
  gate: the un-gated merge is detected and re-verified (AGT-2849).
- Temp and cache hygiene: test fixtures remove their temp roots, a suite-level
  guard keeps the temp root from growing, the review worker redirects and
  cleans its own temp residue, and the pilot preparation cache lives under a
  bounded, documented product-owned root (AGT-2858).

### Fixed

- `UpdateServiceRestartIdentityDrillTests` no longer fails under gate load
  (AGT-2855); `BoardConditionalReadTests`, `DuplicateTaskKeyTests` and
  `V1ReviewPlaneDiagnosticsEndpointTests` share no state with their
  neighbours any more, including a real race in `TaskJsonFile` /
  `TaskMutationService` (AGT-2859).
- The acceptance rail consults the card's integration record and the delivery
  ancestry instead of a separate "pending" computation, and no longer retries
  every 30 seconds (AGT-2856).
- The review executor's `TmpMountTornDown` classifier ignores signature text
  inside test names and output once a test-run summary exists (AGT-2857,
  operator hotfix fcdb68b24).
- A task-server restart no longer exhausts the auto-review post-processing
  deferrals for cards with a passed review; killed gates whose merge was
  pushed later complete on the next pass (AGT-2860).
- The dead `overview-pane/lifecycle-phase.util` re-export shim is gone
  (AGT-2819).

## [0.5.0] - 2026-09-17

Operations release. The Windows integration gate re-runs the tests that
failed once on the same build and records them as flaky instead of failing
the merge, takes its budget from the gate-run policy instead of a hard-coded
30 minutes, and the review executor caches baseline verify results per
repository, baseline and command. Review command watchdogs no longer kill
healthy backend test runs, the adaptive review parallelism advisor reads the
attempt queue it is meant to protect, a degraded result summary no longer
loses a delivered remote run, and the Update Service can complete an upgrade
because the runtime identity check reads the intended manifest. The board
tells the truth about parked and unpickable cards, only reports "delivered"
with proof, and the token panel marks the live run and shows the reasoning
level; task list reads answer 304 with trimmed payloads.

### Added

- A build gate that never reaches a verdict is recorded as an interrupted run.
  The pre-develop gate writes a durable in-flight record before the merge, and
  startup recovery rolls the integration branch back to the exact pre-merge tip -
  the oldest one when several un-gated merges stacked up - or resumes the merge
  whose verdict for that exact SHA is already durable. Affected cards are
  integrated again without a new remote review. A branch whose rollback anchor is
  gone or already published escalates instead of being rewritten (AGT-2849).

- Windows integration gate: one targeted re-run of exactly the failed tests
  on the same build, green re-run keeps the gate green and records the names
  as flaky under the review executor's classification (AGT-2853).
- Review executor: baseline verify results are cached per repository,
  baseline SHA and command (AGT-2843).
- A parked card says why it is parked (AGT-2816); a card that cannot be picked
  says so where it claims to be queued (AGT-2818); "delivered" requires an
  integrated delivery or a named deliverable without code (AGT-2817).
- Token panel on the task Overview shows the reasoning level and separates
  the run hierarchy from the pipeline steps (AGT-2811); "Current" marks the
  live run, not the newest one (AGT-2810).
- ETag/304 for task list and grouped reads with a trimmed payload (AGT-2703).

### Changed

- `integration.status=integrated` now requires the delivery to be reachable from
  the pushed remote integration branch. A delivery that only a local branch or a
  worktree ref can see reports the new `merged-locally` status, naming the
  commits `origin/<branch>` cannot reach. Acceptance and the acceptance rail keep
  moving such a card, because the origin push is a separate, backstopped step
  (AGT-2849).
- The completion contract, the archive guard, and the Human Review accept
  action read the same merge question, so a delivery awaiting only its push is
  no longer refused as an unintegrated delivery and is no longer offered a
  second merge. The badge still names the missing push (AGT-2849).

### Fixed

- The pre-develop merge gate honours the gate-run budget policy (AGT-2846).
- Review command watchdogs (silence, no-CPU-progress) are carried into the
  detached review worker and no longer kill healthy backend test runs
  (AGT-2851).
- Adaptive review parallelism advisor reads the remote attempt queue instead
  of the local post-processing queue (AGT-2848).
- A degraded result summary no longer turns a delivered remote run into a
  lost run (AGT-2850).
- Update Service: the runtime identity check reads the intended build
  manifest so an upgrade can pass (AGT-2847).
- UpdateServiceRestartIdentityDrillTests isolate their update-service
  factory state (AGT-2852); GateFlakyRerunBehaviorTests run on Windows
  (operator fix 651d7267a).

## [0.4.0] - 2026-09-16

Operations release. The review executor and the integration gate stop
needing an operator to recover from their own failures: a ReviewInfra verdict
schedules its replacement attempt, auto-review postprocessing no longer waits
for an executor that is already idle, a coding daemon restart keeps its
detached workers, and a successful run never marks its provider as limited.
Branch reclamation is wired into integration, archive and promotion. The
Windows integration gate prepares the repository with a complete base
environment, runs verify commands without the Studio's own listener, and no
longer fails on tests that only measure the host. The product renders one
disclosure grammar (ADM-17), links dossiers wherever they are named, reviews
the models it actually runs, and shows the true integration state of a card.

### Added

- A card held in a pickup lane now says so where it claims to be queued
  (AGT-2818). `TaskInfo.pickupHold` is a read-time projection built by the pure
  `PickupHoldPolicy` from the same facts the runner admission gate consults, and
  carries the mechanism (dependency gate, dispatch rejection, epic container,
  crash backoff, pickup policy), the specific reason, when the hold started, how
  long it has lasted, and the ways out. A `releaseGate` edge pointing at an
  archived, never released target is now classified `unsatisfiable` rather than
  "waiting", earns the same once-per-card runner warning a dependency cycle
  already got, and renders as "this gate can never open" instead of "waits for
  release". The durable `remoteDispatchRejection` is rendered on the board card
  as well as the detail header, with its code and instant. `GET /api/pickup-holds`
  and a boot sweep list every held card across all projects. Everything here is
  report-only: releasing a validation gate stays an operator decision, so the two
  resolutions are offered and never taken. See
  [`docs/concepts/pickup-hold-visibility.md`](docs/concepts/pickup-hold-visibility.md).

- Branch reclamation (AGT-2793) is now wired into the product path instead of
  sitting unreachable: `BranchReclaimTriggerService` fires after a successful
  delivery integration, after a card archives, and (via a new
  `POST /api/git/branch-reclaim/promotion` endpoint called from
  `scripts/release/promote-develop-to-main.sh --project <name>`) after
  develop is promoted to main. Every deletion is appended to a per-project
  `reports/git-branch-reclaim.jsonl` evidence file and, for the two per-task
  triggers, echoed onto that task's own timeline as a `branches_reclaimed`
  entry.
- A bare-remote integration test seeds all six managed ref namespaces
  (`task/*`, `runner/*`, `delivery/*`, `agent-studio/results/*`,
  `agent-studio/salvage/*`, `agent-studio/quarantine/*`) and asserts exactly
  the expected refs are deleted while proof commits stay reachable from
  `main`; a replay test proves a task can be reissued after its `results/*`
  ref is deleted, and a wiring test suite proves each of the three triggers
  fires on its transition and stays silent when that transition fails or
  never lands.

### Fixed

- The local merge gate no longer hands a verify command the Studio's own
  listener (AGT-2840). `api.sh start` runs the backend through `dotnet run`,
  whose launch profile exports `ASPNETCORE_URLS` into the process environment
  even though the port comes from `--urls`; the gate passed that environment to
  `dotnet test`, and the five `ConnectorProfileTests` that boot
  `WebApplicationFactory<Program>` read the Studio's URL as the connector's own
  and failed with "The connector may listen only on http://[::1]:5031" - only on
  the machine that runs the Studio, sending three already-reviewed cards
  (AGT-2825, AGT-2826, AGT-2827) to Human Review. `HostListenerEnvironment` now
  names the keys that carry a listener (`ASPNETCORE_URLS`, `URLS`,
  `DOTNET_URLS`, the `ASPNETCORE_*_PORTS` pair, and anything under `Kestrel__`)
  and `BuildTestGateRunner` drops them from every verify child, the way the
  preparation gate already curates the prepare script's environment. The
  connector tests additionally boot with those keys set aside, so the class is
  hermetic against any launcher.

- A delivery blocked by the commit candidate gate said so instead of escalating
  without a reason (AGT-2828). WEB-21 captured 12 screenshots, the gate warned
  `binary-surprise` on every one of them, nothing was committed, and the card
  landed in `5e-escalated` with cause `no-completion-signal` and an empty parked
  reason. Now: the gate records what it held back as
  `withheld-commit-candidates.json` on the card (path plus finding codes per
  file); the no-completion-signal park carries its reason through the lane move,
  so the parked marker names the escalation category, the gate, and the count
  instead of being empty, and the card lists which files and why; evidence assets
  under a path the project declares in `ProjectSettings.EvidenceAssetPaths` (a
  recognized asset type at or below 5 MiB) commit without a manual step; and
  `POST /api/tasks/{id}/git/withheld-candidates/commit` is the operator action
  that commits the withheld set after review. Explicit review clears the warnings
  that withheld the files, never a block, so secret material stays refused.

- Concurrent Remote Review workers shared one host-global .NET build server
  (AGT-2831). The attempt workspace fenced every writable path per attempt, but
  Roslyn's `VBCSCompiler` listens on `/tmp/<pipename>` and reusable MSBuild
  worker nodes on `/tmp/MSBuild<pid>`, neither of which honours `TMPDIR`, and
  both keep the working directory of the attempt that started them. At
  `RUNNER_MAX_PARALLELISM=4` a later attempt connected to a server answering
  from a deleted tree and blocked, holding its review slot at near-zero CPU for
  the whole command budget. Every review command - candidate, baseline and
  dependency preparation - now runs with its own server-free build namespace
  (`MSBUILDDISABLENODEREUSE=1`, `DOTNET_CLI_USE_MSBUILD_SERVER=0`,
  `UseSharedCompilation=false`, attempt-local `MSBUILDDEBUGPATH`), applied over
  the immutable plan so a plan can never re-enable a shared server.
- A review verify command that blocks instead of working is now reaped on a
  bounded budget. `RUNNER_REVIEW_NO_CPU_PROGRESS_SECONDS` (default 900, `0`
  disables) kills a command whose whole process tree fails to burn one percent
  of one core within the window and reports the attempt as
  `ReviewInfra/NoCpuProgress`, checked before baseline comparison so a hang is
  never graded as a product regression.

- `BranchRetentionAction.Namespace` and `.TaskKey` were never populated on
  the actions `GitBranchRetentionService.RunRepository`/`ReclaimForTask`
  actually return (always `null`), so the evidence and reason-text those
  actions carry were silently empty for the periodic sweep and every
  per-task reclaim; both fields are now set on every returned action.
- Integration of a local project no longer runs in the developer checkout
  (AGT-2832). Delivery merges happen in a Studio-owned worktree derived from
  the repository path and reset before each integration, so unrelated
  uncommitted edits in that checkout can no longer refuse an integration
  ("Integration working tree has uncommitted changes; refusing to merge", most
  recently QS-100) and a successful merge no longer switches the checkout's
  branch. The worktree stays detached, so the integration branch remains
  available to the person working in the project.

## [0.3.0] - 2026-09-14

Model routing now names a Claude model and a reasoning level per tier instead
of falling back to a positional pick, floors economy mode at Sonnet with low
reasoning, and migrates retired model ids forward. The Update Service stops the
stack before the locked restore, installs a candidate manifest only after a
verified restart, and waits for a cold backend compile. The repository
definition carries an optional release section, Docker Compose brings up the
product without preset credentials, and the task detail shows one header row
for a result with the regression radar below the runs.
### Added

- Economy-mode model routing floor: `sonnet-low` (`claude-sonnet-5`/`gpt-5.6-sol`
  at `low`) is now the lowest tier economy mode may select for feature and bug
  cards, closing a gap where an unrecognized vendor catalogue's positional
  fallback could silently route a Claude CLI card to `claude-haiku-4-5` with no
  thinking level (AGT-2793, AGT-2807). `ModelRoutingPolicyRegistry.Recommend()`
  now always returns an explicit thinking level.
- `POST /api/admin/maintenance/backfill-thinking-levels` reports (default) or
  applies (`apply=true`) a policy-derived `thinkingLevel` for existing cards
  that carry a `model` with no level.
- The model-level badge now renders a visible placeholder when a model has no
  thinking level, instead of omitting the level silently.

## [0.2.0] - 2026-09-13

First tagged Stable release. It moves the Windows Stable from the untagged legacy checkout (cf1997665) to the immutable tag v0.2.0 through the release contract: build manifest, candidate and approved tag, locked dependency restore, runtime identity verification.
### Added

- Project-owned Stable release identity and restore rules, with lock-file and
  exact-pin-plus-registry-integrity validation, fixture coverage, and a legacy
  Stable first-release runbook.
- Stage M1 repository execution definitions, shared preparation manifests,
  content-addressed npm, NuGet, and Playwright caches, Linux Runner stable
  checkouts with leased subject worktrees, proposal cards, and the project
  Settings > Execution surface.
- Durable restart continuity for local and Remote runs, review aspects, and
  pipeline post-steps, including operator-visible bridge and loss events plus a
  Windows Studio release drill.
- Initial open source community and release-hygiene baseline.
- Dossier relevance-review metadata, managed review writes and history,
  configurable review-due policy, and review tags, tooltips, filtering,
  sorting, and viewer recording controls.
- Local run teardown now owns and ends complete Windows and Linux process trees,
  retries worktree removal, renames persistent stale directories aside, and
  periodically sweeps orphan directories that lost their `.git` link. Worktree
  preparation failures are visible on cards and timelines, retry with bounded
  backoff, and park with a path-specific blocker after five attempts. Local run
  admission also warns when a configured project URL port already has a listener.

### Changed

- Dossier list cards now use a wide clamped summary, anchored footer actions,
  copyable keys, and labelled lane-colour references with immediate complete
  tooltips.

### Fixed

- Stable release manifest generation and candidate preflight no longer assume
  a product-wide `backend/packages.lock.json`; Agent Studio now declares and
  commits its NuGet lock, and promotion rejects missing or stale lock state.
- Develop-to-main promotion now supplies a configurable annotated-tag identity
  independently of host Git configuration and records post-gate tag or atomic
  push failures in the durable promotion record.
- Production builds no longer load the task-detail component graph with the
  initial task board bundle, restoring release-budget headroom without raising
  the configured limit.
- Process launches across backend, retention, setup, and repository Node
  scripts now suppress Windows console windows, drain redirected CLI stderr,
  and carry repository-wide regression guards for future spawn sites.
- Public-demo execution-route inventory now includes
  `POST /api/v1/reviews/attempts/{attemptId}/reclaim` in the `Continue` path.
- Frontend release coverage is green again for the `CliAdminPanelComponent`
  smoke test, the `CliModelsPanelComponent` known-CLI grouping test, the
  `ExecutionAssignmentCardComponent` delivery-failure test, the
  `WorkspaceOverlaysComponent` smoke test, and the Dossier and Wiki
  `GlobalSearchComponent` navigation tests. The additionally exposed
  `WorkbenchTabHostComponent` catalogue-backfill test is isolated from
  persisted tab state as well.
