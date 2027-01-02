# Your first task

This walkthrough follows the current Studio UI from the first sign-in to the
first accepted card. It assumes the
[source-built Docker one-box](./docker.md#install-from-this-checkout) is
running on `http://127.0.0.1:4011`, the recommended path in the
[setup guide](./README.md#choose-your-path). The screenshots come from
`frontend/e2e/settings/your-first-task-guide.spec.ts`; see
[Refresh the screenshots](#refresh-the-screenshots).

The order matters: a card only runs when the project has an execution host,
pickup mode **Auto**, and a repository that Studio can verify through
`.agent-studio/project.yml`.

## 1. Sign in as the owner

Open `http://127.0.0.1:4011`. The first sign-in creates the owner account with
the one-time owner code that the stack generated:

```sh
docker compose exec task-server-dev cat /run/agent-studio-secrets/owner_bootstrap_code
```

Do not paste the code into a task, chat, or log. It is consumed when the owner
exists.

## 2. Work through the first-run checklist

While no project exists, Studio opens the first-run checklist on the
**Installation** page after sign-in. It is always available there later
(sidebar Administration > Installation, `#/installation`).
Each step shows **Verified** or **Pending**, read from the Task Server and
fresh host probes; **Refresh** reads them again.

![First-run checklist with its six steps: Owner account, Provider login on an execution host, GitHub read and write access, First project, Execution host, and Proof run](./images/your-first-task/first-run-checklist.png)

1. **Owner account**: verified after step 1 above. In the local profile, no
   owner sign-in is needed; the step reads **Not applicable** and does not
   block the proof run.
2. **Provider login on an execution host**: the sample selects a working coding provider
   on a connected host eligible for the project. For a Task Server project, the
   checklist uses the server's claim checks for fresh CLI execution, fresh
   provider authentication, and any active host-wide authorization block. If the
   Task Server reports a block, the provider step shows the reason even when
   the runner's login badge reads OK. Each provider named by an agent
   step in the review plan needs a fresh probe on the chosen review runner.
   Tool-only review needs repository access and runs without a provider login. Choose **Sign in** next to the host's Codex or Claude badge and
   finish the device sign-in.
3. **GitHub read and write access**: recommended is **connect the GitHub App**
   ([github-app.md](./github-app.md)). The coding runner proves fetch and push
   to the registered origin. The review runner proves fetch with read-only
   access. Both proofs expire after ten minutes. For a coding host you can also choose the **Access method**
   (**Generated deploy key** or **GitHub token**), then **Configure access on
   host** and **Verify read and write**. Verification fetches and pushes a
   temporary ref from a fresh temporary repository that holds only the
   selected credential. For a project without a checkout, it also clones the
   registered URL into backend-managed storage and records that checkout on
   the project.
4. **First project**: **Create project** opens the dialog in step 3 of this
   guide. Enter the **Repository clone URL** and **Integration branch** in that dialog.
5. **Execution host**: for a reviewed project, grant project access to
   `distributed-runner` (coding), `distributed-review-runner` (review), and
   `distributed-integration-runner` (publication) under **Execution hosts >
   Project access**. The one-box stack starts all three. New reviewed projects
   use a Codex code-quality review by default. Give the review host Codex
   access and Git read access, and give the coding and integration hosts Git
   write access. Elsewhere, start
   a runner next to the source checkout in **Workspace Settings > Execution
   Hosts > Set up agent host**
   ([host walkthrough](./linux-runner-host.md#product-onboarding-from-execution-hosts));
   it needs access to the project's Git origin and the Task Server.
6. **Proof run**: covered in step 6 of this guide.

## 3. Create the project

Choose **Create project** in the checklist, or **Add project** on a workspace
row in **Workspace settings > Workspaces**. If the one-box has no workspace,
choose **Create workspace**, give it a name, then open **Create project** again.

Enter the name, check the suggested short code and the workspace, and enter the
existing repository's credential-free clone URL. The closed line of **More
options** names the integration branch and the runner the project gets; open it
to change them. Select **Create project**. Studio registers the origin and pins
coding work to the runner. The dialog then shows each setup step with its state,
and the first step names the stable project ID. You can find it
again under **Environment > Installation** by hovering over the project name.

On an authenticated installation, a host with no project policy cannot claim
work. As the owner, open **Workspace Settings > Environment**, select the
coding role on the chosen host, and expand **Capacity and leases**. Under
**Project access**, set **Claim access** to **Selected projects**, enter the
project ID in **Project IDs**, and select **Apply**. Keep existing IDs when
adding to a policy. The saved allowlist names the projects the host can claim.

The monolith dialog also offers a new repository, and under **More options** a
subfolder, project colour, and a default coding agent.

![Create a project dialog with name, short code, workspace and repository, and More options opened below them](./images/your-first-task/create-project-dialog.png)

The project appears on the board immediately. For the API form, see
[onboard-a-project.md](./onboard-a-project.md).

## 4. Add `.agent-studio/project.yml`

Studio merges a delivery only when a check verified it, or when the repository
declares on purpose that it has none. Until the repository has
`.agent-studio/project.yml`, or a root `.sln`/`.slnx`/`.csproj` or `package.json`
scripts from which commands can be derived, Project Settings shows **No verify
commands defined** with the badge **Merges refused** and a generated schema 2
example for the repository's stack.

For .NET auto-discovery, Studio derives `dotnet build` from the root solution
or project. It derives `dotnet test` when a listed project sets
`IsTestProject` to true or references the .NET test SDK or Microsoft Testing Platform,
including shared MSBuild props. If no test project is found, the build command's
selection reason explains why `dotnet test` was omitted. If project discovery
is inconclusive, Studio retains the test command. Node build, test and lint
scripts are derived independently.

![Project Settings notice No verify commands defined, Merges refused, with a generated project.yml example](./images/your-first-task/project-yml-missing.png)

Commit the file and an executable prepare script to the integration branch of
the product repository, for example for a Node repository:

```yaml
schemaVersion: 2
project:
  id: my-project
stack: [node]
commands:
  prepare: .agent-studio/prepare
  build:
    - npm run build
  test:
    - npm test
  lint: []
```

```sh
#!/bin/sh
set -eu
npm ci
```

```sh
git add .agent-studio/project.yml .agent-studio/prepare
git update-index --chmod=+x .agent-studio/prepare
git commit -m "chore: add Agent Studio project definition"
```

Schema 2 needs the `project.id` block; an existing schema 1 file without it
stays valid. A repository without checks declares that with empty `build`,
`test` and `lint` lists; the gate then records **No build/test defined** and merges.
The authoring rules and the smallest valid file are in
[pipeline.md](../../system/domains/pipeline.md#minimal-repository-execution-definition-aow-15).

**Test reports.** Review reruns each `test` command on the delivery and on the
integration branch. Each command must print a summary that names at least one
completed test, such as `dotnet test` (`Total tests: N`), Vitest or Jest
(`Tests N passed`), or TAP output from `node --test` (`# tests N`). A test
command that exits without such a report is retried once and then settles as
`ReviewInfra/TestReportUnavailable` (or `BaselineUnavailable` for the
integration branch), so the card does not integrate. Do not list a command
that runs zero tests; leave `test` empty instead. Details:
[review.md](../../system/domains/review.md) ("Missing test reports").

## 5. Set execution location

Open the project's **Project Settings** and find **Execution location**. For a
Task Server project, select a specific coding runner to pin the project. This
changes the routing for the project's Ready queue. Existing capability
requirements and the project slot limit still apply. The selected runner needs
project access and must pass the normal claim checks.

For local project settings, the card holds two independent controls:

- **Pickup mode**: **Auto** ("Ready tasks are offered automatically."),
  **Manual** (only explicit starts), or **Paused** (holds pickup and keeps the
  location). Choose **Auto**.
- **Execution location**: the host, the same choice as in the dialog. Change
  it here if the project still says **Local**.

If the project still runs on **Local**, the card warns "Local coding is
disabled on this orchestrator. Coding tasks need a runner host with a source
checkout before they can start." Ready cards then show an
`execution-placement` pickup hold whose **Open Project Settings** button
leads to this card. Select the runner host to clear it. **Try it** (**Start probe**) checks the code channel, develop branch,
toolchain, and a no-op run on the selected host.

![Execution location card with Pickup mode Auto selected and the Local coding is disabled warning for a project still on the local host](./images/your-first-task/execution-location-auto.png)

## 6. Queue the first task

Two ways, both small and checkable:

- **Proof run** in the checklist: tick "This project is a disposable demo
  repository." and choose **Create sample card**. It queues "First-run proof:
  add a project overview" in **Ready**, and the checklist follows it through
  coding, review, and integration. The button is enabled only after the
  other five steps are verified. For a Task Server project, the checklist uses
  the saved coding runner pin. It finds the same sample for that installation,
  project, and runner after refresh or a repeated request. To verify a second
  host, set the demo project's execution location to that runner, return to
  the checklist, and create its sample. The sample adds a runner-specific entry
  to the overview so each coding host can make a change in the same repository.

  **Verified** on a Task Server project requires a successful attempt claimed
  by the pinned runner, a matching fenced result on the remote, a passing review
  by a separate executor under the project's review policy, and a completed
  publication command for that same result and review. A completed coding run
  with publication still pending leaves the receipt pending.
- **Add task** on the board or in the project tab, with a prompt such as:

  > Title: `docs: add Project Overview doc`
  >
  > ```
  > Read the repository's existing README and top-level folders to understand
  > what this project is. Write a short overview at docs/project-overview.md
  > covering:
  > - what the project does (1 paragraph)
  > - the main folders and what lives in each
  > - how to run it locally (commands only, no setup theory)
  >
  > Keep it under 80 lines. End your reply with [[TASK_DONE]].
  > ```
  >
  > Lane: **Ready** · CLI: the one you signed in on the host

Tasks that look small but tell you nothing:

| Don't queue | Why |
|---|---|
| Single-line questions such as "what is 1 + 1" | The agent answers and exits without a file change. No diff, no commit, no signal. |
| "Refactor module X" without a brief | Open scope; the run is long and the failure mode unclear. |
| "Run all tests and report" | Exercises no write path and depends on test quirks the agent does not know yet. |
| Anything that needs unwritten repository conventions | Day-one tasks should work from a cold read of the README. |

## 7. Watch it run

The board shows the card moving **Ready -> In Progress -> Post Processing ->
Human review**:

- **Ready**: with pickup mode **Auto**, the selected host claims the card.
- **In Progress**: the Activity Log streams the CLI's tool calls; the detail
  panel shows a live `git diff` once the agent writes.
- **Post Processing**: the build and test gate runs the `project.yml`
  commands, and review runs on the review host.
- **Human review**: waiting for your decision. A card that needs a decision
  earlier lands in **Escalated** instead.

If the card stays in **Ready**, check the pickup mode and execution location
(step 5) and the checklist's provider step.

## 8. Review and Accept

Open the card in **Human review**. The **Result** tab shows the run summary
and the review grade; **Code Review** and **Evidence** show the diff and the
review evidence. The header holds the lane action:

- **Accept** moves the card to **Accepted**. Until the delivery is integrated
  into the integration branch, the button reads **Await integration** and is
  disabled.
- The **More task actions** menu (**⋯**) offers **Send back to Ready (re-do)**
  and **Send to Backlog**.

![Task detail of a card in Human review with the Result tab open and the Accept action at the right of the header](./images/your-first-task/human-review-accept.png)

The screenshot's card was placed in **Human review** by the test, so it also
carries an operator-decision banner and no review grade. A card that went
through a real run shows its review result in the same places.

When the overview document is in the integration branch and the card is in
**Accepted** (or the checklist shows the proof run as **Verified**), the
installation works end to end. From there, queue real work and leave pickup
on **Auto**.

## Creating tasks programmatically

To script task creation (bulk seeds, follow-up batches, triage), use the Task
API instead of the dialog. Read
[the Task API skill](../../../.agents/skills/task-api/SKILL.md) first. It covers
the operator token file for a networked installation, project identity (send
the short code or `PROJ-NNN` id in the `project` field rather than a raw
`watchPath`), and ready-to-use Node templates. Keep `agent` and `cliType` on
the same real CLI value (`claude`, `codex`, `copilot`, or `gemini`).

If something goes sideways, check [troubleshooting.md](./troubleshooting.md)
before opening a bug.

## Refresh the screenshots

The images in `images/your-first-task/` come from the isolated Playwright
stack. The runner list in the dialog is the only stubbed response, because
that stack has no runner host:

```sh
PW_DOC_SCREENSHOTS=1 npm --prefix frontend run e2e -- e2e/settings/your-first-task-guide.spec.ts
```
