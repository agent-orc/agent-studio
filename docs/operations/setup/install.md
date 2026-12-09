# Install Agent Studio

> **Status (2026-11-09): no release is published yet.** The download URLs on
> this page (`releases/latest/download/...`) return 404, and the
> `ghcr.io/agent-orc` images are not anonymously pullable. Until the first
> GitHub Release exists, use the
> [source-built Docker one-box](./docker.md#install-from-this-checkout); the
> [setup guide](./README.md#choose-your-path) names the path for each
> situation. This page describes the installer for that first release and
> later ones.

The working installation path is a source checkout with the one-box Compose dev
profile. Install Docker Engine with Compose v2, then run these commands from the
repository root:

```bash
git clone https://github.com/agent-orc/agent-studio.git
cd agent-studio
scripts/compose-distributed-bootstrap.sh
AGENT_STUDIO_VERSION="$(cat VERSION)" docker compose --profile dev up --build --wait task-server-dev orchestrator-engine-dev studio-bff-dev orchestrator-api-dev web-dev agent-host-distributed-dev agent-host-review-distributed-dev agent-host-integration-distributed-dev
```

The release installer described below is planned for a published release. Its
Linux `install.sh` checks the distribution and x64 architecture, verifies
`agent-studio-setup` against `SHA256SUMS`, and starts guided setup. Debian,
Ubuntu, and Fedora are tested. The executable's release version is the default
image tag, and setup verifies each downloaded archive before use.

## Docker installation

Install and start Docker Engine with Compose v2 on Linux, or Docker Desktop with
the WSL2 backend on Windows. Check `docker compose version` and `docker info`.
Docker Desktop on Windows and macOS requires a paid subscription for larger
companies; Docker Engine on Linux does not. The Docker installation runs as
your user and does not request elevation. The Windows executable reports
the Docker Desktop install link if Docker or WSL2 is unavailable.

After a release is published and three consecutive nightly installation runs
pass, this guide can document the release download commands. The script will
download the matching setup executable and `SHA256SUMS`, verify the executable,
and start setup.

The Linux bootstrap and setup executable download public release assets
anonymously and check their published SHA-256 values before use. For private
release files, use the internal artifact service. Set
`AGENT_STUDIO_ARTIFACT_BASE_URL` to its HTTPS release path and
`AGENT_STUDIO_ARTIFACT_CLIENT_CERT` and `AGENT_STUDIO_ARTIFACT_CLIENT_KEY` to
the PEM paths for the host's read-only workload identity. Trust the issuer
through the host trust store. The service supplies the original assets and
`SHA256SUMS` under `v<version>/`. The unversioned Linux bootstrap uses
`latest/`. Keep the identity scoped to that service. It must return the file
from the requested origin in a successful response. The private download path
refuses redirects. An offline setup directory with the matching checksums
also works through `--release-dir`.

The Release workflow also accepts `workflow_dispatch` with
`mode=release-candidate`. It runs the same Linux Docker and native and Windows
native and connector install smoke tests, then uploads a
`release-candidate-<commit-sha>` artifact to the workflow run. That mode does
not push images or create a GitHub Release. The archive contains both setup
executables, four Linux archives, the Windows archive, `install.sh`,
`SHA256SUMS`, and notes extracted from the matching `CHANGELOG.md` section.
The `candidate-images` run artifact carries the same local images used by the
Docker smoke test in numbered archive parts; load it with
`cat candidate-images.tar.zst.part-* | zstd -dc | docker load` before an offline
scenario rehearsal.
The Windows archive includes the Studio browser files and `agent-host.exe` for
the native Windows installer to consume.

For a tagged release, all install smoke jobs finish before any GHCR push. The
workflow first pushes all eight images under `sha-<commit>` staging tags,
records the previous `v<version>` and `latest` digests, then promotes those
tags. A failed copy restores touched tags to their previous digests and removes
new tags before the job fails. The GitHub Release is created only after every
tag is promoted. Anonymous pulls are checked afterward and reported in the
workflow summary. The networked install stages private images from the
identity-authenticated internal OCI registry by digest.
[Networked artifact delivery](./networked-deploy.md#internal-artifact-delivery) covers the host settings.

On Windows PowerShell, download `agent-studio-setup.exe` and `SHA256SUMS` from
the same release. Compare the SHA-256 value for the executable:

```powershell
(Get-FileHash .\agent-studio-setup.exe -Algorithm SHA256).Hash
.\agent-studio-setup.exe
```

An unsigned setup executable may trigger Windows SmartScreen. After checking
its SHA-256 against `SHA256SUMS`, choose **More info**, then **Run anyway**.
Signed builds use the release workflow's optional certificate secret.

### Windows native installation

The Windows default uses no Docker. Setup checks the Windows version, Git for
Windows, 20 GiB of free space, and loopback ports 4011, 5031 and 5071. It
offers repair on a re-run and preserves the task database unless `uninstall
--purge` is used. The verified win-x64 archive contains Task Server, Engine,
the Studio backend, the Studio browser bundle and a local Runner. Boot-time
Scheduled Tasks run without a login and launch their child processes hidden.

Open [http://127.0.0.1:4011](http://127.0.0.1:4011) after setup. On a new
guided installation, setup prints the owner bootstrap code once. An unattended
run leaves it only in the protected file. Its copy under
`%ProgramData%\AgentOrchestrator\owner-bootstrap.code` has an owner, SYSTEM and
Administrators ACL; enter it on the first owner sign-up. The one-time code is
armed by Task Server and cannot be replaced by re-running setup.

The wizard detects Codex and Claude and offers an npm installation and login
for the account that owns the Runner task. An unattended answer file that
selects a missing provider installs the pinned Node.js Windows x64 package
from nodejs.org when node or npm is missing, verifies its SHA-256 against the
release manifest, and then installs the provider CLI through npm. When a provider or GitHub access is
selected, setup asks for that Windows account's password through a hidden
prompt so Task Scheduler can start the Runner at boot with the user's
credential profile.
The password is sent to Task Scheduler through setup stdin and is not written
to the manifest. `providerCli: "skip"` leaves a visible login step before
coding. GitHub access choices are Git Credential
Manager, a protected fine-grained token file, or an SSH deploy key for a
specified project. Setup reads the current user's existing Git Credential
Manager entry without an interactive prompt and copies its secret into an
ACL-restricted credential file for the boot-time Runner task. A supplied token
is handled the same way. The manifest records only the choice. Deploy-key
setup prints the public key and lets a guided user add it to the GitHub
repository before checking access. The guided check can be retried or deferred;
an unattended install leaves the access check for a later guided repair with
the same deploy-key answer file. Each SSH project remote receives its own
key and a matching Git URL rewrite, so re-running setup for another project
keeps the earlier project's key.

For CI, supply the same decisions through an answer file:

```json
{
  "target": "native",
  "releaseDirectory": "C:\\release-assets",
  "installDirectory": "C:\\ProgramData\\AgentStudio",
  "providerCli": "skip",
  "gitAccess": "skip"
}
```

`gitAccess: "token"` also needs `gitTokenFile`, an existing ACL-restricted
file; `gitAccess: "deploy-key"` needs `gitRemote` in GitHub SSH form. No
token value belongs in the answer file. For unattended native setup, add
`runnerPasswordFile`, an existing ACL-restricted one-line file, whenever
`providerCli` or `gitAccess` is not `skip`. Native setup writes the decisions to
`installation.json`. `update`, `rollback` and `uninstall` reuse the recorded
installation; `uninstall --purge` also removes data and credentials.

For a native Windows install, `installation.json` has a `Decisions` object.
Its `providerCli` and `gitAccess` values record the selected options;
`gitRemote` records the repository URL or an empty string. After a deploy-key
install, `gitProjects` is a JSON array of repository URLs whose keys are in
the protected configuration directory. The object contains no passwords,
tokens, private keys, or token-file paths. A repair or update preserves these
choices unless the operator supplies new ones.

For Docker, the default UI is [http://127.0.0.1:4011](http://127.0.0.1:4011).
That stack includes one runner container. A one-shot bootstrap creates principal tokens
in a persistent Docker volume with mode `0600`. The installer writes its
versioned Compose bundles, `.env`, and state to
`~/.local/share/agent-studio` on Linux or `%LOCALAPPDATA%\AgentStudio` on
Windows. It waits for Compose services and the browser health endpoint.
Configure provider CLI and Git credentials for the runner before executing
coding tasks; see [Docker operations](./docker.md). The current one-box API
has the [documented route-coverage limit](./docker-compose-connector-gap.md).

## Unattended install, offline bundle, update, and removal

An answer file can provide the mode, target, release, port, and connector
values (`serverUrl`, `tokenFile`):

```json
{
  "mode": "studio",
  "target": "docker",
  "uiPort": 4011,
  "releaseDirectory": "/path/to/release-assets"
}
```

Run `agent-studio-setup --unattended --answer-file answers.json` (or the
`.exe` on Windows). The release directory must contain the versioned
`agent-studio-compose-<version>.tar.gz` and `SHA256SUMS`. The installer still
pulls images from the registry. Add `--offline` when the pinned images have
already been loaded into Docker on an isolated host; this skips the pull and
prevents Compose from pulling a missing image.

Use a newer verified executable and run `agent-studio-setup update` to pull
its version, retain the previous images and Compose bundle, and verify health.
`agent-studio-setup rollback` restores the previous version. An unsuccessful
update attempts to restart the installed version. Run
`agent-studio-setup uninstall` to stop and remove containers while retaining
the data volumes; add `--purge` to remove the volumes and installer files.

For native Linux, an answers file also accepts `listenUrl`, `runnerName`,
`executionUser`, `agentCli`, `gitRemote`, `gitPushRemote`, `gitAccess`,
`gitUsername`, `gitTokenFile`, `gitSshKeyFile`, `role`, and `maxParallelism`.
Secret values never go in the file. Give paths to owner-only join-token and
GitHub-token files. Unattended runs require a signed-in provider CLI; guided
runs can start Codex device authorization or Claude sign-in for the execution
user.

## Installation journeys, preflight, and re-runs

`agent-studio-setup` is one installer for four journeys. `--journey` selects
the installer mode:

| Journey | Mode | Purpose |
| --- | --- | --- |
| `one-box` | `studio` | Whole system on one machine; a workstation is a placement |
| `join-host` | `agent-host` | Add a runner host to the existing Task Server |
| `attach-studio` | `connector` | Attach Studio to a remote Task Server |
| `relocate-authority` | `control-plane` | Move Task Server and engine to an always-on box |

Each run prints the journey's facts first: prerequisites, storage, release
pin, human identity, project origin, first runner and budgets. It then prints
the checkpoints the journey must reach. Run `agent-studio-setup preflight
--journey NAME [--server-url URL] [--backup-path PATH]` to check a host
without changing it. Install runs the same checks first. A failed check names
its recovery action; for example `wsl --install`, `wg-quick up wg0`, the
private CA certificate, or `chmod 600` for a token file. Checks that the
journey does not need report `n/a`. Docker and Compose are required only for
`--target docker`; a Windows connector does not require Hyper-V or 20 GiB
of repository space. One-box and join-host preflight checks `git --version`
and names the Git installation step when Git is unavailable.
For Docker targets, preflight distinguishes a missing Docker installation, a
stopped engine, and denied access to the Docker socket. On Linux, denied access
prompts the user to join the `docker` group and log out and back in before
retrying.
For a fresh one-box Docker install, setup checks the selected browser port
before it changes services and suggests `--ui-port` if another process owns it.
The [installation scenario harness](../testing/installation-scenarios.md)
records release and nightly candidate checks and their current proof limits.

Preflight probes the existing authority that the run will contact. A
`join-host` run decodes its join token first and probes the authority URL in
that token. A malformed token fails before any check, and a `--server-url`
that differs from the token's URL is refused. `attach-studio` and
`relocate-authority` probe `--server-url`; an interactive connector install
asks for the URL and token file before preflight, so prompted values pass the
same checks. A journey that needs an authority fails the `Authority URL` check
when no URL is known. A fresh one-box or `--mode control-plane` install does
not probe the URL it is about to serve. Reachability is probed for `https`
and loopback `http` URLs. An unreachable authority reports a connectivity
failure; certificate trust is checked only for `https`, after a TLS handshake.
With `--target docker` on Windows, execution runs in Linux containers under
Docker Desktop with WSL 2, and the host advertises `linux-x64`. With the
default native Windows target, the packaged local Runner is a Windows host;
its execution still follows the per-run isolation rules of AGT-W51.

The installer writes an owner-only `installation.json` manifest. It records
the installation id, release pin, principal names, project origin, first
runner and budgets, and never secrets. Re-running install keeps the id,
principals and data. An interrupted install resumes when you rerun it with the
same release. An interrupted `update` resumes when rerun with its target
release; `installation.json` marks that pin as `updating` until health succeeds,
while `install-state.json` retains the observed running release. Finish the
interrupted update before rollback, so a stale previous-release pin cannot be
activated. A different release needs `update` or `rollback`, and the
installer rejects a downgrade over preserved data. Setup records a new release
pin only after that release passes artifact verification and before services
change. An unavailable or mistyped version therefore leaves no pin, and a
rerun with the corrected version proceeds. If another setup run changed
`installation.json` in the meantime, setup stops instead of overwriting it. Token and join-token files
must be owner-only; the installer does not accept secrets as arguments or in
answer files. `uninstall` keeps data and the manifest, so a later install
keeps the same installation id. Only `--purge` deletes them. On Linux native
hosts, pass the installed role (`--journey one-box` or `--journey join-host`),
and use `--target native` for a one-box host. The installer stops and disables
the owned systemd units; an explicit purge also deletes that role's local
configuration, release tree and state. On a Docker control-plane host, purge
removes the Compose volumes. The separately mounted off-host backup remains.
For delegated Linux modes, `--install-dir` selects the configuration root used
by both install and uninstall. An explicit purge removes that root and the
role's installed release and state; it does not delete the default
configuration root when a different root was selected.
`checkpoints.jsonl` records observed installer checkpoints with host,
platform, setup version and release provenance. A rollback records its release
as `retained`, not as verified in that run. A connector records
`authority-reachable` only for the install that probed the authority. Install
records identity bootstrap, authenticated canary and recovery checkpoint as
`not reached`; `accept` observes them. Linux native single and control-plane
manifests live under `/etc/agent-orchestrator`; the agent-host manifest lives
under `/etc/agent-host` (or `--install-dir` when supplied).

### Acceptance

After a one-box install, bootstrap the first human session, register the
canonical Git project origin, and enrol the first runner with finite coding
and review budgets. Until acceptance passes, a one-box `installation.json` has
phase `awaiting-acceptance`; service health alone does not change it to
`complete`. Native Linux setup writes the one-time owner code to
`<orchestrator-config-root>/owner_bootstrap_code`; read it as the installation
administrator for the first owner form. Then run acceptance on the authority
host:

```bash
export AGENT_ORCHESTRATOR_CANARY_COMMAND='/path/to/detached-canary'
agent-studio-setup accept --server-url https://tasks.wg.internal \
  --token-file /path/to/management.token [--backup-path /path/to/backups]
```

`accept` reads the management token from an owner-only file and sends it only
to the Task Server. It stops at the first checkpoint it cannot observe. That
checkpoint is recorded as `not reached` with the next action, and the command
exits with code 2:

1. `identity-bootstrapped`: the Task Server accepts the token and lists active
   studio, engine and runner principals. A runner must have contacted it.
2. `recovery-checkpoint`: without `--recovery-checkpoint`, `accept` creates a
   [full backup set](./task-server.md#full-backup-sets) and has the Task Server
   verify it. That run records `recovery-set-verified` and names the set.
   Rehearse that set's restore into an isolated empty store, write
   `BACKUP_SET.rehearsal.json` as described for relocation below, and rerun
   with `--recovery-checkpoint BACKUP_PATH/full/BACKUP_ID`. The rerun
   recalculates the set's file and set hashes. It requires a rehearsal receipt
   for this installation id and a matching Task Server verification.
3. `authenticated-canary`: `accept` runs `AGENT_ORCHESTRATOR_CANARY_COMMAND`,
   the canary contract that `update-docker.sh` already uses. It is bounded to 60
   minutes. The command receives `AGENT_STUDIO_INSTALLATION_ID`,
   `AGENT_STUDIO_SERVER_URL` and `AGENT_STUDIO_TOKEN_FILE` (a path, never the
   token value). It must drive the provider-authenticated coding, review and
   canonical publication canary; the
   [deployment scenario](../testing/deployment-scenario.md) defines that
   evidence. An unset command leaves the checkpoint pending. A non-zero exit or
   timeout is recorded as `failed`.

When all three checkpoints are observed in the same run, `accept` records
`accepted` and sets the phase to `complete` (exit 0). It refuses to complete a
manifest that another setup run changed during the canary. A rejected token is
reported as an invalid credential. `accept` also applies to a relocated
authority after network cutover.

`relocate-authority` is the final certification step of the gated migration.
First drain the source, resolve every attempt, enter Maintenance and create a
full backup set. Verify it with `task-server backup verify-full BACKUP_ID` and
rehearse `restore-full` into an isolated empty store. Freeze the source and
retain its `installation.json`, D6 runtime manifest, credentials, repository
origins and network configuration. Stage the complete set in the new host's
Task Server backup directory, start that target in Maintenance, and place the
source `installation.json` at the destination configuration root. Follow the
[Task Server recovery procedure](./task-server.md#full-backup-sets) for the
data and archive paths.
Keep the old authority in Maintenance until cutover is proven.

Record the rehearsal result in `BACKUP_SET.rehearsal.json`, beside the backup
set directory. Its JSON fields are `backupId`, `setSha256`, `installationId`,
`verified: true` and `restoredIntoEmptyTarget: true`; use the id and hash from
the Task Server verify result. Run:

```bash
agent-studio-setup --journey relocate-authority \
  --source-manifest /path/to/source/installation.json \
  --recovery-checkpoint /path/to/full-backup/BACKUP_ID \
  --authority-frozen --backup-path /path/to/offhost-backups \
  --server-url https://new-authority.wg.internal \
  --token-file /path/to/target-management.token
```

The installer recalculates the full set's file and set hashes and compares
the staged installation id, release, principal names and project origin
with the frozen source. It then calls the target's authenticated full-set
verify and restore endpoints in that order. Task Server calculates an identity
digest from the verified snapshot's authority id, principals, human accounts,
projects and project URLs, then checks the live store against it after restore.
The installer requires matching verify and restore digests and rereads the
destination manifest before marking relocation complete. It refuses a missing
target, changed identity, damaged set, failed API verification or missing
rehearsal receipt. It does not start a fresh Task Server over restored data. The freeze
and rehearsal receipt are operator evidence; the installer cannot independently
observe the old host's mode. Keep admission closed until the authenticated
canary, private HTTPS cutover and recovery check pass; run `accept` on the
new authority for that. A completed relocation records the set hash it restored.
A rerun with that same recovery set does not restore it again. An authority
that was installed in control-plane mode or relocated earlier is still
restored from a new set. Setup sends the Task Server protocol header on every
management call.

### Check installation facts in Studio

Open Workspace Settings, then Execution Hosts. The Installation checkpoints
section reads the Task Server installation id and owner bootstrap state, the
current human session and browser origin, each registered project's canonical
repository and latest per-runner origin probe, the server release reference,
and the full-backup inventory. The host rows below it show the observed daemon
versions, role slot budgets and capability freshness. A role progresses from
enrolled to connected to capability ready; a project still needs its own
repository proof and placement admission. A successful host probe from another
project or runner does not establish this project's access.

The first-owner form asks for the installer owner code only while the Task
Server reports an armed code and bootstrap is still open. Once the owner exists,
the code is consumed; later sign-ins do not use it. A rejected code leaves the
first-owner form open so the operator can correct it and retry.

Studio cannot infer installation completion from service health, or a verified
recovery from a listed backup. Read `installation.json` and `checkpoints.jsonl`
on the authority host for the accepted release, canary and phase. Check the
off-host set, its integrity verification, matching empty-target rehearsal
receipt and restored inventory before declaring recovery complete. A missing
checkpoint names its action in the panel; refresh after repairing it. Keep
the AGT-2739 fake-CLI scenario separate from the provider-authenticated
coding, review and publication canary required by `accept`.

## Native installation without Docker

`--target native` installs services instead of containers. It is the path for
hosts without Docker, or where the Docker Desktop subscription does not fit.

On Windows, run the executable from an elevated terminal (or choose
**Run as administrator**). Only this path needs elevation:

```powershell
.\agent-studio-setup.exe --target native
```

It verifies `agent-orchestrator-<version>-win-x64.zip` against `SHA256SUMS`.
It then installs the [Windows fallback](./windows-fallback-runbook.md) (D6)
services as start-up scheduled tasks, using the primary-profile settings:

| Service | Scheduled task | Endpoint |
| --- | --- | --- |
| Task Server (mode Normal) | `AgentOrchestrator-TaskServer` | `http://127.0.0.1:5071/readyz` |
| Orchestrator Engine | `AgentOrchestrator-Engine` | none |
| Studio backend | `AgentOrchestrator-StudioBackend` | `http://127.0.0.1:5031/healthz` |
| Studio UI and API edge | `AgentOrchestrator-StudioConnector` | `http://127.0.0.1:4011/healthz` |
| Local runner | `AgentOrchestrator-Runner` | registers with Task Server |

Where the installer writes:
- Binaries go to `C:\AgentOrchestrator\release-<version>`, with a `current`
  junction pointing at the active release.
- Configuration and generated credentials go to `C:\ProgramData\AgentOrchestrator`.
  Credential files are readable only by the installing account (the tasks run
  as that account), SYSTEM, and Administrators.
- Installer state and task data go to `C:\ProgramData\AgentStudio`.

The installer waits for Task Server, the backend, and the UI edge, then checks
the board through the edge. The edge forwards versioned task routes to the
standalone Task Server, which owns the single SQLite task store. The backend
uses its Task Server proxy profile and keeps legacy task routes closed.

`update`, `rollback`, and `uninstall` work the same way as for Docker. An update
stops the tasks, activates the new release, and keeps configuration and data.
Rollback re-activates the previous staged release. `uninstall` removes the tasks
and binaries but keeps configuration and task data; `--purge` removes those too.

The win-x64 release contains the Studio browser UI and the local runner. Native
Windows setup installs all five tasks and opens Studio at
`http://127.0.0.1:4011/` without Docker.

On Linux, `sudo ./agent-studio-setup --target native` runs the systemd
single-machine profile. It installs the Task Server, Engine, an agent host, and
the Studio API, BFF, and UI service. The local UI is
`http://127.0.0.1:4011/`. The first-owner code is kept in
`/etc/agent-orchestrator/owner_bootstrap_code`. Setup also writes an owner-only
`/etc/agent-orchestrator/join.token` for adding agent hosts later. Use a newer verified setup
executable with `sudo agent-studio-setup update`, or run
`sudo agent-studio-setup rollback` for the retained previous release; see
[multi-machine setup](./multi-machine.md).

## Connector and remote topologies

A Windows device can connect to a remote Task Server without running one
locally. From an elevated terminal:

```powershell
.\agent-studio-setup.exe --mode connector --server-url https://tasks.example.com --token-file .\studio.token
```

This installs only the Studio connector task on `http://127.0.0.1:5031`. The
token is copied to `C:\ProgramData\AgentOrchestrator` with restricted access.
The upstream must use HTTPS, or HTTP on a loopback address.
[switch-upstream.ps1](./windows-fallback-runbook.md) keeps working against the
configuration it writes. The backend connector profile with a pinned upstream
certificate ([D4b](./docker-compose-connector-gap.md)) is a separate profile.

For a remote Linux topology:
- `--mode control-plane` installs the Task Server and Engine with Docker
  Compose ([control-plane-docker.md](./control-plane-docker.md)). Add
  `--target native` (or `systemd`) for the systemd services.
- `--mode agent-host --join-token-file <path>` (or `--join`) joins a runner.

These remote modes accept the Linux options described in
[multi-machine setup](./multi-machine.md). Every mode translates `native` and
`systemd` the same way, with or without `--unattended` or `--answer-file`.

## Finish setup in Studio

After the service starts, sign in as the owner using the installer bootstrap
code. Studio opens the first-run checklist; it is also available later in
Settings. It reads owner, project, host, provider, and repository status from
the active authority and host probes. For a standalone Task Server, use the
checklist to start provider device login on a runner, register the first
repository, configure GitHub access, issue a remote Linux join token if needed,
and create the proof card. The GitHub verification button checks both fetch
and push on the selected host. In the local profile, the same action stores
credentials under the backend service account, clones the registered origin
when no checkout exists, and verifies read and write. The card is complete
only after coding, review,
and integration are recorded. See [identity and project bootstrap](./identity-and-project-bootstrap.md)
for credential custody and the host receipt contract.

## Installer screens

These captures render the executable's actual help output and a dry run with
a simulated Docker command. They show the CLI flow, but do not prove a live
stack on Windows or Ubuntu.

![Installer command help, mocked terminal presentation of actual CLI output](./images/installer-help--mocked.png)

![Installer dry run, mocked terminal presentation with simulated Docker prerequisite checks](./images/installer-flow--mocked.png)
