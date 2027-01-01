# Central Skills Library

Reusable specialist workflows that any CLI agent (Claude Code, Codex,
Copilot, Gemini) can pick up and follow. Architecture documented in
[`docs/concepts/skills-architecture.md`](../../docs/concepts/skills-architecture.md).

Skill format: each subfolder is one skill with a `SKILL.md` at its root that
states when to invoke, hard rules, process, and anti-patterns. Larger skills
add `scripts/`, `references/`, and `tests/` siblings.

## Active skills

| Skill | When to invoke | Folder |
|-------|----------------|--------|
| **Operator** | Operate a Studio installation with the `studio-op` CLI. Core: when to invoke, the package and command overview, and the watch loop. Start here; it names the `operator-*` package for each command and runbook. | [`operator/`](operator/SKILL.md) |
| **Operator guardrails** | Every operator session, before the first write: setup check, confirmation levels, guardrails, what stays with the Owner, reporting to the Owner, anti-patterns. | [`operator-guardrails/`](operator-guardrails/SKILL.md) |
| **Operator card work** | Archive cards, prepare cards and follow-up rounds, Owner-confirmed override batches, triage and throughput. | [`operator-cards/`](operator-cards/SKILL.md) |
| **Operator routine operations** | Workspace roles and the other routine `studio-op` commands (continue, move, park, brief, goals, hosts, backups, security, routes, review step models). | [`operator-routine/`](operator-routine/SKILL.md) |
| **Operator runbooks: deploy** | Runbooks server-first deploy and develop stop from an environment fault. | [`operator-deploy/`](operator-deploy/SKILL.md) |
| **Operator runbooks: batch gate** | Runbooks base-verdict quarantine, stuck batch flight, lost pending push and unreadable batch record. | [`operator-batch-gate/`](operator-batch-gate/SKILL.md) |
| **Operator runbooks: Ready queue** | Runbooks stalled Ready queue and switch the fleet to one provider and back. | [`operator-ready-queue/`](operator-ready-queue/SKILL.md) |
| **Task API** | Create / move / triage tasks via HTTP. Required reading for any CLI work that touches the task queue. | [`task-api/`](task-api/SKILL.md) |
| **Regenerate README** | Rewrite `README.md` from current product reality (after a load-bearing change). | [`regenerate-readme/`](regenerate-readme/SKILL.md) |
| **Runtime log analysis** | Inspect backend / runner / CLI logs after an incident. | [`runtime-log-analysis/`](runtime-log-analysis/SKILL.md) |
| **Tool use inspection** (`studio/tool-use-inspection`) | The Operations warden reviews the weekly digest for failed calls, retries, repeated reads, polling and timeout reruns. | [`tool-use-inspection/`](tool-use-inspection/SKILL.md) |
| **Visual design** | UI work whose acceptance is visual quality: dashboards and charts, structure and topology canvases, interactive 3D scenes, small games, landing pages, Dossier document pages. Content first for technical views, Studio style tokens only, direction first, desktop and phone screenshots in both themes, rubric critique, at least one iteration. | [`visual-design/`](visual-design/SKILL.md) |
| **Design: editorial** (`design/editorial`) | Design lead direction for a whole product: typography-led, calm, reading first. One accent colour, strict type scale, long-form layout, illustrations only where they explain. Check page: [`references/check.html`](design-editorial/references/check.html). | [`design-editorial/`](design-editorial/SKILL.md) |
| **Design: playful** (`design/playful`) | Design lead direction for a whole product: bold colour roles, a recurring character, purposeful motion, still AA-accessible and fast. Check page: [`references/check.html`](design-playful/references/check.html). | [`design-playful/`](design-playful/SKILL.md) |
| **Studio Angular** (`studio/angular`) | Angular coding in Studio. Component structure, rendering, shared UI and focused frontend verification. | [`studio-angular/`](studio-angular/SKILL.md) |
| **Studio .NET** (`studio/dotnet`) | C# and .NET coding in Studio. Feature ownership, policy and reliable mutation ordering. | [`studio-dotnet/`](studio-dotnet/SKILL.md) |
| **Studio design** (`studio/design`) | Studio visual implementation and concept work. Hard lint rules, soft review rules and visual evidence. | [`studio-design/`](studio-design/SKILL.md) |
| **Work app** (`studio/work-app`) | Write or update a work app or report for the owner: one HTML file with a JSON data block, tabs, stable reference ids and decisions the owner copies into the chat. Validate with `--work-app validate`. | [`work-app/`](work-app/SKILL.md) |

The Studio, design-direction, operator and Task API packages use the [role skills sidecar contract](../../docs/system/contracts/role-skills.md#package-sidecar).
The operator skill is one core package (`studio/operator`, at most 1,800
estimated tokens) and six `operator-*` packages of kind `task-procedure` (at
most 5,000 estimated tokens each) that require the core (AGT-5255, SL-D6).
After an approved edit to the machine-readable design rules, run
`node frontend/scripts/generate-design-skill.mjs` from the repository root.
The design rule tests in frontend lint check the generated section. Run
`node frontend/scripts/generate-design-skill.mjs --check` for the standalone check.

## How to add a skill

1. Pick a slug (kebab-case, descriptive). Create `.agents/skills/<slug>/`.
2. Write `SKILL.md` with the standard sections (see existing skills as
   templates).
3. Add a row to the table above.
4. If the skill ships scripts: put them under `scripts/` and reference them
   from `SKILL.md`.
5. To install the package in the backend catalogue, add a valid `skill.json`
   following the [sidecar contract](../../docs/system/contracts/role-skills.md#package-sidecar).
   Use a unique skill id and include every additional instructional file in
   `deliveryFiles`. The backend embeds package files automatically, excluding
   `scripts/` and `tests/` subtrees. Packages without a sidecar are absent
   from the Skill library. Duplicate ids produce error rows and cannot be selected.
6. Add a pointer in [`AGENTS.md`](../../AGENTS.md) when the skill is
   load-bearing for a category of work agents already do.

## How agents find this

**Managed runs.** Studio matches the role declarations and package triggers
against the run mode and forecast or brief paths. It resolves releases, project
pins and dependencies, then fits whole packages into the shared 6,000-token
budget. The local or remote prompt carries the selected `SKILL.md` and
`deliveryFiles` between platform rules and the task. Check **Skills delivered**
on the card for versions, digests and reasons for omissions.

**Delivery check.** Before review, Studio checks the changed paths against
the frozen selection. A newly matched skill that fits gets one extra turn in
the original CLI session to check the diff. Revision 2 records extensions or
optional omissions. Required overflow blocks delivery. See the
[selection and receipt contract](../../docs/system/contracts/role-skills.md#run-selection-and-receipts).

**Direct CLI sessions.** Follow the project's [AGENTS.md](../../AGENTS.md)
to this table, open the relevant `SKILL.md` and follow its references. This
also works for skills without a sidecar and for operator and task-api, which
have catalogue entries but no role declaration. Direct lookup produces no
managed receipt. See the [migration table](../../docs/concepts/skills-architecture.md#legacy-skill-migration)
for package sizes and the [workspace guide](../../docs/concepts/skills-architecture.md#create-and-share-a-skill)
for upload and exchange.

Native discovery differs per CLI (checked on agent-runner-01, AGT-3957):

- **Codex** (0.166.0) lists every `SKILL.md` under `<worktree>/.agents/skills/`
  by name and description in every run; nothing extra is needed.
- **Claude Code** (2.1.305) reads `<worktree>/.claude/skills/`, not
  `.agents/skills/`. A skill that Claude Code must find natively gets a
  relative symlink `.claude/skills/<slug> -> ../../.agents/skills/<slug>` and a
  matching `!.claude/skills/<slug>` line in the root `.gitignore`. The
  library stays the only copy. A Windows checkout without `core.symlinks` gets a plain file instead of the
  link, so Claude Code on such a checkout does not see the skill; the
  `AGENTS.md` pointers still lead to it.

Run `bash scripts/sync-skills.sh` from the repository root to create or repair
the shared links on a checkout with symlink support. For a new shared skill,
add its slug to the required links in the script and allow its Claude link in
`.gitignore`. The [Skill sync workflow](../../.github/workflows/skill-sync.yml)
runs `bash scripts/sync-skills.sh --check` and rejects missing required links,
wrong targets, and directories that duplicate a central skill. If the sync
command finds a real file or directory at a link path, move it aside before
retrying so local edits are preserved.
