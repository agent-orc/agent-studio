# MVP presentation capture runbook

This runbook produces the 16:9 product media used by the MVP slide deck and
landing page. Capture uses only the deterministic ADR-0056 pinned workspace.
Never point the capture process at a production workspace.

The source of truth for the ordered outputs is the
[MVP presentation storyboard](../../concepts/mvp-presentation-storyboard.md).

## Safety gate and demo reset

Before any capture, confirm all of the following:

- The visible project picker contains only `Demo App` and `Demo Platform`.
- The cards use `DEMO-*` or `PLAT-*` keys. Stop immediately if any real project
  or task name appears.
- Browser notifications, email, chat overlays, password managers, and desktop
  notifications are closed or suppressed.
- The output folder contains no earlier production capture.

Reset the default pinned demo store from the repository root:

```sh
node scripts/seed-demo-workspace.mjs
```

The seed refuses the production workspace root. After reset, open the demo
backend configured for `C:\Projects\agent-taskboard-workspace-demo`, select
`Demo App`, and verify the visible keys again. Do not point ScreenToGif or OBS
at the stable or production browser window.

For an interactive owner-day walkthrough, seed a separate demo root with
`node scripts/seed-demo-workspace.mjs --root <demo-root> --owner-day`. This
variant fits task timestamps into the current local day and places active
Progress and Auto Review cards minutes before boot. It adds twelve cards for
34 total, including five Auto Review cards, a refused completion claim, a red batch diagnostic, and a
concept card linked to the two open decisions in `DEMO-W2`. The refusal and
red batch are labelled simulated card evidence in the card results; they do
not start a live batch gate. Re-seeding replaces this variant with the chosen
variant. Use the default pinned variant for repeatable presentation captures.

Cards with pipeline history also carry `task.json` token receipts derived from
the same step models, timestamps, and four token counters as
`pipeline-execution.json`. The project and workspace Token usage views read
those durable receipts for the current day in the owner-day variant. DEMO-24
includes an invented model without a list price; its tokens remain visible and
the cost view marks the estimate incomplete. The workspace-root
`adhoc-usage.jsonl` remains a separate historical input.

Owner-day also creates a disposable local Git origin for Demo App. DEMO-5,
DEMO-6, and DEMO-14 have published delivery commits, simulated passing gate
receipts, and current-brief content passes, so the real acceptance dry run
lists them as ready and the normal Accept action can complete them. DEMO-19
has the same integration evidence but a content concern: its delivery brief
must name the result SHA and receive a new content review. Its Review concerns
action offers a continue round. No provider credentials or external remote are
used. These records are invented demo evidence, not a claim that a live gate
ran during seeding.

For an isolated owner-day browser scene, pass `--state-root <demo-root>/data`
and set `XDG_DATA_HOME` to that same directory before starting the backend.
The seed then writes the red batch manifest, phase, run and failed-test receipt
into the instance-local batch store and enables the Demo App batch panel. Keep
`DeliveryChain:Guarded=false`, the runner in manual mode, and the remote gate
host on a `.invalid` name. This scene is inspectable but cannot run a gate.
Use the backend's `Testing` environment for this frozen scene so its pilot does
not repair the simulated red phase. The isolated `owner-day` Playwright profile
sets that environment automatically.

Each demo `WatchPaths` entry needs a `RootPath` (or `RepositoryPath`) pointing
at its project folder, not only a `Path`. The seeded Wiki tree and the Dossier
gallery live in `<RootPath>/docs`, and without that entry no repository root
resolves and both surfaces stay empty.

## The two pinned inputs

The seed reads two committed files and invents nothing at generation time:

| Input | Owns | Origin |
|---|---|---|
| [pinned-seed.json](../../../scripts/presentation-capture/pinned-seed.json) | Projects, the task list per lane, and the escalated decision card. | Sanitizing export of a real board (see below). |
| [pinned-demo-content.json](../../../scripts/presentation-capture/pinned-demo-content.json) | Both Wiki trees, the six-state Dossier gallery, and the card-to-document edges. | Authored. Knowledge content of a publicly browsable instance is never exported from a workspace. |

Both are rendered by one generator, so a page and a Dossier stay in the same
voice and a pinned re-seed has byte-identical visitor content and Git commit
ids. The generator commits each project's Wiki and Dossiers, writes a project
registry with `DEMO` and `PLAT` key prefixes and reserved next counters, and
writes the backend's array-shaped tag registry. Acceptance coverage for the seed
(byte-identical generation, all lanes, all Dossier lifecycle states, and the
data boundary of the visitor surface) runs with:

```sh
node --test scripts/seed-demo-workspace.test.mjs
```

## Updating the pinned snapshot from real data

Pinned is the source rule for documentation and marketing captures. A real
board and task may be used only during an explicit snapshot update: the export
rewrites project names, paths, repository references, and task keys to the
`Demo App` / `Demo Platform` and `DEMO-*` / `PLAT-*` vocabulary, fixes the time
base, and writes a versioned JSON snapshot. Review the resulting diff for
private data before committing it. The normal capture command never reads the
source workspace.

```sh
node scripts/presentation-capture/export-pinned-seed.mjs \
  --source-root <workspace-root> \
  --project <source-project-key> \
  --task <source-task-key> \
  --secondary-project <optional-source-project-key>
```

## Deterministic stills with Playwright

The focused accessibility check uses the same isolated, pinned demo seed and
captures the activity rail with keyboard focus in both themes. Build the backend
in Debug first; the check publishes that assembly into the temporary prebuilt
stack. In a managed task, its screenshots and axe reports go to
`$JOB_RESULTS_DIR`:

```sh
bash scripts/presentation-capture/run-accessibility.sh after
```

The spec checks the board, Needs you, a Human Review card (Task, Activity, and
Result tabs on the wide layout), an escalated card, a Dossier, and the usage
sheet at 1280 and 390 CSS pixels in light and dark themes. It runs the WCAG 2
A/AA, 2.1 A/AA, and 2.2 AA axe rules, reports every violation, and fails on any
critical or serious one (AGT-3835). Each state also leaves an `a11y-*.png`
review screenshot. The `before` argument captures baseline rail
screenshots without running assertions. It restores the audited rail's
pre-fix accessibility attributes in the browser; the visual markup is the same.

From the repository root, one command resets a temporary demo store, starts an
isolated dynamic-port backend and frontend, captures every still in both
themes, and tears the stack down:

```sh
npm --prefix frontend run docs:presentation
```

The command uses marketing mode, a 1920x1080 CSS viewport, and a device scale
factor of 2. Each presentation PNG is therefore 3840x2160 and scales cleanly into a
1920x1080 slide. Outputs are written to
`docs/assets/images/presentation/`. Do not resize the source files before
placing them in the deck. Fit them proportionally inside the slide frame.

The filenames include their order, theme, and `--pinned` source claim. A failed
dimension check fails the Playwright run instead of leaving a soft screenshot
in the output set.

The operator website page adds seven paired scenes, numbered 09 through 15.
Their authored scenario copy lives in `pinned-seed.json` under
`operatorScenes`. The Playwright capture opens the isolated pinned installation
and places clearly labeled scenario panels beside its demo board, card and chat.
These panels illustrate operator records without making a token or a live host
part of the public demo. The page source is
[Operate Studio from your coding agent](../../website/operator-agent/index.html).
The website owner (MKT/AOW) integrates and publishes the page.

The operator capture is also runnable by itself after the demo stack is up:

```sh
cd frontend
PW_VISUAL_CAPTURE=marketing npx playwright test \
  e2e/visual-evidence/operator-page-capture.spec.ts --project=visual-evidence
```

For the delivery proof, run the focused capture twice from a fresh demo reset,
save the ordered SHA-256 lists under `$JOB_RESULTS_DIR`, and compare them.

The two landing-page pairs render at most three Playwright-owned annotation
labels. They are enabled by default and are part of the browser DOM at capture
time, not a later image edit. Disable them for a clean product-only variant:

```sh
PW_PRESENTATION_ANNOTATIONS=0 npm --prefix frontend run docs:presentation
```

For a reproducibility check, run the command twice and compare the ordered PNG
hash list. In a managed task, store both lists and the comparison under
`$JOB_RESULTS_DIR`.

## Silent loops with ScreenToGif

Use ScreenToGif only for storyboard rows marked as a silent loop.

1. Reset and verify the demo workspace using the safety gate above.
2. Set the browser window to 1920x1080 and 100 percent browser zoom. Keep the
   application full frame visible. Record one theme per loop as named in the
   storyboard.
3. In ScreenToGif Recorder, select a 1920x1080 capture region and 15 fps. Turn
   audio off. Keep the webcam absent.
4. Enable cursor capture. Use a restrained high-contrast cursor halo and click
   ring. Keep the pointer still when the viewer should read.
5. Rehearse the path once, reset the starting surface, then record 6 to 10
   seconds. Pause for about one second at the first and last states so the loop
   is readable.
6. In the editor, remove setup frames, accidental hover noise, and dead time.
   Keep the interaction at normal speed. Add no narration or baked-in caption.
7. Export GIF for maximum slide compatibility. If the deck supports embedded
   MP4 loops, also export H.264 at 1920x1080 and 15 fps using the same basename.

Use the exact storyboard filename, including theme and `--pinned`. Review the
loop at slide size and confirm it restarts without a distracting jump.

## Narrated backup with OBS Studio

The narrated backup is optional and contains microphone audio but no webcam.

1. Create an OBS scene named `MVP Demo Only` with one Window Capture source for
   the verified demo browser. Do not use Display Capture when Window Capture is
   available.
2. Add one microphone input. Remove or disable every Video Capture Device and
   webcam source. Disable desktop audio to avoid notifications or meeting audio.
3. Set Base Canvas and Output Resolution to 1920x1080, Common FPS to 30, and
   output to MKV using the high-quality recording preset. MKV protects the take
   if recording is interrupted.
4. Set the browser to 1920x1080 at 100 percent zoom. Use the dark theme named in
   the storyboard. Keep the cursor visible with the operating-system cursor
   emphasis enabled, but do not add a large novelty cursor.
5. Reset the demo, rehearse the storyboard from start to finish, then record a
   60 to 90 second take. Leave two seconds of silence at both ends.
6. Check microphone level before the take. Peaks should remain below 0 dB and
   normal speech should sit roughly between -18 dB and -6 dB.
7. Use OBS `File > Remux Recordings` to create the final MP4. Name it exactly as
   listed in the storyboard. Confirm that it has microphone audio, no desktop
   audio, no webcam, and no production data before sharing it.

## Final quality check

- Every still exists in both themes and is exactly 3840x2160.
- Silent loops contain no audio or webcam and use the requested theme.
- The narrated backup is 1920x1080 at 30 fps, microphone only, with no webcam.
- Captions live in the deck, not baked into product media.
- Every filename matches the storyboard and contains `--pinned`.
- Two consecutive capture runs produce identical SHA-256 values for all four
  landing-page PNGs in storyboard rows 07 and 08.
- A second person checks the first and last frame of every motion asset for
  production data before it leaves the operator machine.

## Weekly Design walk

Run the walk capture from a clean checkout of the current develop build with
the .NET SDK, Node dependencies and Playwright Chromium installed. Linux hosts
also need a socket inspection tool supported by the backend launcher, such as
`lsof` or `ss`.

```sh
scripts/agent-check.sh frontend-e2e e2e/visual-evidence/design-walk.spec.ts
```

The focused wrapper boots an isolated backend with the pinned Demo App and
Demo Platform seed. The spec checks the backend through the dev fixture,
waits for each mapped view, and fails on uncaught page errors. It writes 36
1440 x 900 product PNGs named `<view>-<theme>.png`, with the matching images
under `reference/` and the input routes, rules, and Design skill beside them.
The completed folder appears in the Playwright output directory or under
`JOB_RESULTS_DIR` on managed runs. Set `DESIGN_WALK_OUTPUT` to choose a new
folder explicitly.

For weekly operation, set the backend's `DesignWalk__DevelopCheckout` to an
absolute path to a maintained develop checkout with those prerequisites and
without `backend/appsettings.Local.json`. Set `DesignWalk__ArtifactRoot` to
an absolute path on persistent storage accessible to the backend. The capture
worker stays idle until both paths are set. Configure the Design lead
workspace's usage time zone to match the installation process time zone.

The worker starts on Fridays at 06:30 installation time. It publishes the
bundle as `<artifact-root>/design-walk-YYYY-MM-DD/` only after all images
pass. It retries failed captures during Friday and reuses a complete bundle
after restart. The existing Friday 07:00 Design lead occurrence consumes that
Friday's bundle and uses the existing session and proposal allowances. The
runner waits for that bundle during the normal claim window. Keep published
bundles available while reports or proposals refer to their screenshots.

The session checks the soft rules and rechecks findings from its latest
completed walk. The department report's optional `designWalk` field holds
the walk id, all findings with view, theme, rule id and screen region, counts
by rule, and the previous walk id with per-rule changes when available. The
report also displays the counts in its findings line. The publication requires
`team-member.report.publish`.

The walk uses `team-member.proposal.draft` to group findings into at most two
card proposals when the reviewed AGT-5042 concept card is available in the
member's project scope. Its optional `designWalk` evidence holds `triggeredBy`
(the walk id), rule ids, and screenshot paths relative to the artifact root.
The normal proposal decision promotes the approved draft into Preparation,
carrying the walk id into the card's `triggeredBy` field.

### Design walks in Progress & Story

`GET /api/projects/{project}/design-walks` (permission `project.read`, 404
`project-not-found` for an unknown project id or name) lists the walks of the
project's workspace newest first, since a walk reviews the whole Studio. It
reads the completed Design lead reports with a `designWalk` field and the
proposal items whose `designWalk.triggeredBy` names the walk; it starts no
capture. Each walk has `id`, `date` (the Friday), `week` (ISO, `2026-W50`),
`publishedAt`, `previousWalkId`, `findingCount`, `countsByRule`, `rules`
(`ruleId`, `kind`, `statement` from the bundle's rules, `count`, `change` to
the previous walk or null), `findings` and `proposals`. A finding carries
`view`, `theme`, `ruleId`, `region`, `before` (last walk's capture of the same
view and theme) and `after` (this walk's capture); each capture is
`{ walkId, path, url }` with `path` relative to the artifact root, or null on
the first walk or when the bundle is no longer kept. A proposal carries
`itemId`, `title`, `state` (the team member item state), `project`,
`ruleIds`, `cardKey` once the team lead accepted it, and the card's
`cardTitle` and `lane` while it is on the board.

`GET /api/projects/{project}/design-walks/{walkId}/captures/<view>-<theme>.png`
serves a capture of a listed walk from `DesignWalk__ArtifactRoot` and answers
404 for any other walk, file name or missing capture. The Progress & Story
view (`#/progress`) shows one entry per walk below the milestones; with All
projects it reads every project of the workspace and keeps each walk once.
