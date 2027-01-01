# Separate AGT-DEV and AGT-PROD identities

AGT-DEV and AGT-PROD are two Studio installations. Each one has its own GitHub
App, runner enrollments, deploy and registry identities, provider accounts and
studio-op profile. A DEV identity can never write a PROD repository, claim PROD
work, write `clusters/prod/` or change the active PROD release digest.

This runbook applies the Owner decisions of 13 December 2026 (AGT-5031):

- **D6** (AGT-4893): separate GitHub Apps and deploy identities, each bound to
  one target.
- **D7**: separate provider accounts, with a capped DEV canary.
- **D8**: two explicit studio-op profiles.
- **E3**: a deploy is a commit of release digests to the environment
  repository, and Flux in the cluster applies it.

The recommendations are in the [AGT-DEV and AGT-PROD Dossier](../../agt-dev-prod/index.html).
Some work is handled by other cards:

- [AGT-5033](#related-cards) places the runners and services on the KORI k3s.
- AGT-5036 owns the PROD promotion and its approval.

Steps marked **Owner** need the Owner's accounts. This repository holds no
credentials. It holds the names of identities and scopes, the profile examples
and the dry-run check.

## The authorization matrix

[`deploy/identities/authorization-matrix.json`](../../../deploy/identities/authorization-matrix.json)
lists every identity with its environment, credential custody and grants. Each
grant is an action on a resource. Anything that is not granted is denied. To
evaluate every expectation and isolation rule, run the dry run:

```sh
node deploy/identities/authorization-matrix.mjs dry-run          # table, exit 0 = pass
node deploy/identities/authorization-matrix.mjs dry-run --json   # full decision table
```

The repository lint runs the same check as `environment-identities` in
`node scripts/lint-repository.mjs`. It also runs mutation cases that must fail.

| Identity | Environment | Holds | Credential |
|---|---|---|---|
| `agt-prod-github-app` | PROD | Repository tokens for the AGT and customer repositories | PROD Task Server secret store |
| `agt-dev-github-app` | DEV | Repository tokens for rehearsal repositories only | DEV Task Server secret store |
| `prod-coding-runner`, `prod-integration-runner` | PROD | Claim PROD work, write PROD repositories, bill PROD provider accounts | PROD enrollment, purpose `coding` |
| `prod-review-runner` | PROD | Claim PROD reviews, read PROD repositories | PROD enrollment, purpose `review` |
| `dev-coding-runner`, `dev-integration-runner` | DEV | Claim DEV work, write rehearsal repositories, bill DEV provider accounts | DEV enrollment token, purpose `coding` |
| `dev-review-runner` | DEV | Claim DEV reviews, read rehearsal repositories | DEV enrollment token, purpose `review` |
| `studio-release-builder` | release | Push release images | File named by `STUDIO_REGISTRY_TOKEN_FILE` |
| `studio-dev-puller` | DEV | Pull release images, read only | File named by `STUDIO_REGISTRY_TOKEN_FILE` (DEV cluster pull secret) |
| `studio-prod-puller` | PROD | Pull release images, read only | File named by `STUDIO_REGISTRY_TOKEN_FILE` (PROD cluster pull secret) |
| `studio-dev-deployer` | DEV | Write `clusters/dev/` of the environment repository | SSH deploy key in the file named by `STUDIO_ENV_REPO_KEY_FILE` |
| `prod-approved-promotion` | PROD | Write `clusters/prod/`, including the active release digest | Promotion workflow of AGT-5036 |
| `flux-dev`, `flux-prod` | DEV, PROD | Read their own cluster folder | Read-only deploy key in the cluster |
| `studio-op-agt-dev`, `studio-op-agt-prod` | DEV, PROD | studio-op routes of their own installation | Owner-only `operator-token` beside each profile |

Scripts read the registry token and the environment-repository key only at run
time, from the files that `STUDIO_REGISTRY_TOKEN_FILE` and
`STUDIO_ENV_REPO_KEY_FILE` name. These files are never read from the
repository. A deploy script checks its inputs before it uses them:

```sh
# The credential file is a regular, owner-only file outside the repository:
node deploy/identities/authorization-matrix.mjs credential --identity studio-dev-deployer
# Every changed path is in a folder this identity may write:
node deploy/identities/authorization-matrix.mjs authorize --identity studio-dev-deployer \
  --paths "$(git diff --name-only --cached | paste -sd, -)"
```

AGT-5033 set the DEV origin `https://studio-dev.kori.internal` in the matrix
and in the DEV profile example. Replace the placeholder PROD origin
`https://studio.example.test` with the real one when PROD moves. The dry run checks that the two
origins and the two meter labels differ, and that each App's callback uses its
own installation's origin.

## 1. GitHub Apps (Owner)

Each installation has its own App. The private key of one App never reaches
the other installation. [GitHub App](github-app.md) describes how Studio uses
an App. The settings below separate the two Apps.

**AGT-PROD** keeps the App it uses today. In **Settings > GitHub** on PROD,
check that its installation covers the AGT and customer repositories and no
rehearsal repository.

**AGT-DEV** gets a new App:

1. Sign in to Studio at the DEV origin. Open **Settings > GitHub** and choose
   **Connect GitHub**. Studio creates the App from its manifest and writes the
   private key and client secret straight into the DEV secret store. If you
   create the App by hand instead (**Use an App that already exists**), use
   these settings:
   - App name: `agent-studio-dev`, or any name that contains `dev`.
   - Homepage URL: the DEV origin.
   - Callback URL and Setup URL: `https://<DEV origin>/github-app/callback`.
     Do not add the PROD origin.
   - Webhook: off.
   - Repository permissions: Contents **Read and write**, Metadata **Read**.
     Do not grant Workflows. The protected publication path stays with PROD.
   - Where the App can be installed: **Only on this account**. If the
     rehearsal repositories are in a separate rehearsal organization, choose
     **Any account** and install the App only there.
2. Install the App with **Only select repositories** and choose only the DEV
   rehearsal repositories. Never choose the AGT repository or a customer
   repository.
3. Key custody: if you downloaded a `.pem` file to create the App by hand,
   paste it into DEV **Settings > GitHub**. Then delete the download
   (`shred -u <file>.pem`). The key lives only in the DEV Task Server secret
   store. Never copy it to a PROD host or into this repository.
4. Authorize the App with your GitHub account when Studio asks. This confirms
   the installation, as described in [GitHub App: Connect](github-app.md#connect).

**Runner enrollment.** DEV runners enroll only with enrollment tokens from the
DEV installation. Use the networked enrollment path,
[networked Task Server: Enroll a runner](networked-task-server.md#enroll-a-runner),
started on the DEV origin:

- Coding and integration runners use purpose `coding` (`repository.write`).
- Review runners use purpose `review` (`repository.read`, read access only).
- Request only rehearsal projects.

PROD's Task Server has no record of a DEV principal, so a DEV runner cannot
claim PROD work. The DEV runner roles run as pods on the KORI k3s and enroll
from there ([DEV install, step 9](../agt-dev/install.md#9-enroll-the-dev-runner-roles)).

## 2. Environment repository and registry (Owner)

E3: a deploy commits release digests to the environment repository, and Flux
applies them. Agents never hold cluster-admin rights. The repository has the
folders `clusters/dev/` and `clusters/prod/`.

1. Create the environment repository as a **private** repository. Each folder
   holds the Flux sources and the release digests that AGT-5030 and AGT-5033
   define.
2. **`studio-dev-deployer`**: create an SSH key pair on the host that runs the
   DEV deploy script, as the script's service user:

   ```sh
   umask 077
   ssh-keygen -t ed25519 -N '' -C studio-dev-deployer -f ~/.config/agent-studio/studio-dev-deployer
   ```

   In the environment repository, go to **Settings > Deploy keys** and add the
   `.pub` file as `studio-dev-deployer` with **Allow write access**. Set
   `STUDIO_ENV_REPO_KEY_FILE` to the private key path in the deploy script's
   environment file.
3. **Protect `clusters/prod/`**: go to **Settings > Rules > Rulesets** and
   choose **New push ruleset**, named `prod-folder`.
   - Restrict file paths: `clusters/prod/**`.
   - Bypass list: only the promotion actor of AGT-5036. Do not add **Deploy
     keys** to the bypass list.

   A push from the DEV deploy key that touches `clusters/prod/` is then
   rejected.
4. **Keep the rest of the repository fixed**: add a second push ruleset,
   `env-layout`.
   - Restrict file paths: `*`, `.github/**` and every other top-level folder
     except `clusters/**`.
   - Bypass list: the repository admin role.
5. **Protect history**: add a branch ruleset on the default branch that blocks
   deletion and force pushes.
6. **Flux read keys**: during Flux bootstrap, the operator installs one
   read-only deploy key per cluster: `flux-dev` in the DEV cluster and
   `flux-prod` in the PROD cluster. Bootstrap is cluster-scoped, so it follows
   the [DEV install runbook](../agt-dev/install.md#3-ingress-controller-environment-repository-and-flux)
   of AGT-5033. Each Flux reads only its own folder (`--path
   clusters/dev` or `--path clusters/prod`).
7. **Check the rule**: the dry run proves the matrix. To check GitHub itself,
   make a scratch clone with the DEV deploy key and try to push a change under
   `clusters/prod/`. GitHub must refuse the push. Do not merge the scratch
   branch.

**Registry identities.** Release images use GHCR (`ghcr.io/agent-orc`), as
[Releases](../releases.md) describes. If AGT-5030 chooses another registry,
keep the same three identities and the same scopes.

- **`studio-release-builder`** pushes. In GitHub Actions, the release workflow
  uses `GITHUB_TOKEN` with `permissions: packages: write`. Outside Actions, use
  a separate machine account. Give it a classic token with only
  `write:packages`, stored in the file named by `STUDIO_REGISTRY_TOKEN_FILE` on
  the build host. GHCR has no push-only token, so `write:packages` also allows
  pulls. The matrix grants the identity push only, and nothing pulls with it.
- **`studio-dev-puller`** and **`studio-prod-puller`** pull read only. Create
  one machine account for each, with a classic token that has only
  `read:packages`. In each package's **Package settings > Manage access**,
  give that account the **Read** role. Each cluster gets only its own pull
  token as an image pull secret, created from the file named by
  `STUDIO_REGISTRY_TOKEN_FILE`. Neither puller is ever given **Write**.

## 3. Two studio-op profiles (Owner)

Each installation has one explicit profile, with its own HTTPS origin, client
ID and owner-only token file. The examples are
[`agt-dev.studio-op.json`](../../../deploy/identities/studio-op/agt-dev.studio-op.json)
and [`agt-prod.studio-op.json`](../../../deploy/identities/studio-op/agt-prod.studio-op.json).

A config with a `profile` key refuses these overrides with
`profile-ambient-override` (exit 3), before any request:

- `STUDIO_OP_TOKEN`
- `AGENT_STUDIO_API_TOKEN`
- `STUDIO_OP_URL`
- `--token-file`

The config must also name `url` (HTTPS), `clientId` and `tokenFile` (or
`credential`), or it is refused with `config-invalid`.

1. For each installation, create an API token with role `operator`: open
   **Settings > Access > API tokens** on that installation's origin.
2. Each concurrent decision watcher needs its own OS user and home. The watcher
   lock is in the home's `~/.config/agent-studio`, whichever config you select.
   Two watchers in one home block each other. As each profile's user, install
   the profile and paste the token:

   ```sh
   umask 077
   mkdir -p ~/.config/agent-studio/profiles/agt-dev
   cp deploy/identities/studio-op/agt-dev.studio-op.json ~/.config/agent-studio/profiles/agt-dev/studio-op.json
   # Replace the example url with the DEV origin, then:
   cat > ~/.config/agent-studio/profiles/agt-dev/operator-token   # paste, Enter, Ctrl-D
   chmod 600 ~/.config/agent-studio/profiles/agt-dev/operator-token
   ```

   Do the same with `agt-prod` as the PROD profile's user. The relative
   `tokenFile` resolves next to its config, so each profile reads only its own
   token.
3. Select a profile only with `--config` or `STUDIO_OP_CONFIG`. A wrapper does
   not need to clear variables, because a profile refuses them. To unset them
   in a shell, run
   `env -u STUDIO_OP_TOKEN -u AGENT_STUDIO_API_TOKEN -u STUDIO_OP_URL studio-op ...`.
4. **Check each profile after creating the Apps**, before granting any deploy
   scope:

   ```sh
   studio-op auth status --config ~/.config/agent-studio/profiles/agt-dev/studio-op.json
   studio-op auth status --config ~/.config/agent-studio/profiles/agt-prod/studio-op.json
   ```

   Each output starts with `Profile:     agt-dev (client id agt-dev-operator, …)`
   or the PROD equivalent. It names that profile's own token file, `bound to`
   its own origin, and `Server: authenticated`. If the two outputs show the
   same origin, token file or client ID, stop and fix the configs.

`tools/studio-op/test/profiles.test.mjs` proves this resolution with
placeholder token files and two stand-in installations: each installation
receives only its own profile's bearer and client ID. More detail is in
[studio-op: Set up the token](studio-op.md#set-up-the-token-owner).

## 4. Provider accounts and the DEV live-probe cap

DEV spends separate provider accounts, labelled `agt-dev`. Its live probes
(the real provider request a runner makes to prove sign-in and access) are
capped by spend and by concurrency. PROD is not capped.

**Owner steps to create the DEV accounts:**

1. **Claude**: create a separate Anthropic account for DEV, with its own email
   address and its own subscription or Console organization. Do not invite it
   to the PROD organization. If it bills through the Console, create a
   workspace named `agt-dev` (**Settings > Workspaces**) and set that
   workspace's monthly spend limit.
2. **Codex**: create a separate OpenAI account or project for DEV, named
   `agt-dev`. Set that project's monthly budget in the project's limits
   settings.
3. Sign in to each CLI on the DEV runner hosts only, as the DEV runner service
   user. Use the [CLI re-login runbook](cli-relogin-runbook.md) and keep a
   separate CLI home per installation:
   - DEV runner services set `CLAUDE_CONFIG_DIR=/var/lib/agent-studio-dev/cli/claude`
     and `CODEX_HOME=/var/lib/agent-studio-dev/cli/codex`.
   - PROD runner services keep their own homes.
   - Never copy a provider credential file between the two installations.
4. Use the meter labels `agt-dev` and `agt-prod` everywhere: provider
   workspace or project names, the Task Server cap, and the matrix. The dry
   run refuses a shared label.

**DEV cap (Task Server configuration).** The DEV Task Server sets:

```json
{
  "TaskServer": {
    "InstallationEnvironment": "dev",
    "DevLiveProbeCap": {
      "MeterLabel": "agt-dev",
      "DailySpendCapUsd": 2.00,
      "EstimatedProbeCostUsd": 0.02,
      "MaxConcurrentProbes": 2,
      "LeaseSeconds": 45
    }
  }
}
```

The values above are starting points. Set `EstimatedProbeCostUsd` from the
DEV account's observed cost of one minimal probe request. Use the same keys as
environment variables, for example `TaskServer__InstallationEnvironment=dev`
and `TaskServer__DevLiveProbeCap__DailySpendCapUsd=2.00`.

PROD keeps the default `InstallationEnvironment` of `prod` and sets no cap.
The Task Server refuses to start if `InstallationEnvironment` is anything
other than `prod` or `dev`, or if it is `dev` with an incomplete cap.

**How the cap works:**

- Before each real provider request, the runner asks
  `POST /api/v1/runners/{runnerId}/live-probe/{provider}?instanceId=…`. The
  runner asks only when its local pacing and daily budget already allow the
  request. The server announces this route as `live-probe-admission-v1`.
- Each admission is charged `EstimatedProbeCostUsd` against
  `DailySpendCapUsd` for the UTC day. It also holds one of
  `MaxConcurrentProbes` slots for `LeaseSeconds`, which must be longer than
  the runner's 30-second request deadline.
- The ledger is the Task Server table `live_probe_admissions`, so a restart
  keeps both the day's spend and the held slots.
- A refusal returns `allowed: false` with the reason `dev-spend-cap` (retry at
  the next UTC midnight) or `dev-concurrency-cap` (retry when the earliest
  slot frees), plus `meterLabel`. The runner skips the request, keeps the
  provider's current status and logs
  `provider-auth live probe not admitted provider=… reason=… meter=agt-dev`.
- A PROD server answers `uncapped` and writes nothing.
- A runner on a server without `live-probe-admission-v1` keeps the old
  behaviour. That includes the monolith backend, which, like the existing
  provider-canary permit, does not offer the route. The cap therefore needs
  DEV runners connected to the standalone Task Server.
  `node deploy/identities/authorization-matrix.mjs` does not check this. The
  DEV installation of AGT-5033 runs the networked monolith, so its runners
  are not capped yet ([DEV install, known limits](../agt-dev/install.md#known-limits)).
  Once DEV runners connect to a standalone Task Server, check that the
  capabilities in its answer to `POST /api/v1/protocol/compatibility` include
  `live-probe-admission-v1`.
- Verification of a newly issued credential during renewal is outside the cap.
  The Owner starts it, and it is a single request.

The cap covers live probes only. The DEV provider accounts' own limits bound
all other DEV spend, including real coding runs.
`task-server.Tests/LiveProbeAdmissionTests.cs` shows four things:

- DEV admission stops at the spend cap.
- DEV admission stops at the concurrency cap.
- The spend survives a restart.
- PROD admission is unaffected by the same values.

## Related cards

- AGT-5030: the Studio k3s package and its release images.
- AGT-5033: the DEV installation files for the KORI k3s, runner and service
  placement, and Flux bootstrap.
- AGT-5036: the PROD gate with the Release manager role, and the
  `prod-approved-promotion` identity and workflow.
