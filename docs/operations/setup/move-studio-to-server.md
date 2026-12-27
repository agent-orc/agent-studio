# Move Studio to a server

Application lifecycle D15, option B (decided 17.10.2026): Studio leaves Stable on the workstation and runs on agent-runner-01 as the networked monolith stack in Docker, published as `robert.omgai.dev` through the Cloudflare proxy. The server's load containment comes from AGT-3213. This page is the procedure. One script performs it: [`scripts/migration/move-studio-to-server.sh`](../../../scripts/migration/move-studio-to-server.sh). Background on the pieces it combines:

- [studio-website.md](./studio-website.md): the networked Compose stack (API, frontend, Caddy edge), `setup.sh`, backup and update.
- [monolith-control-plane-docker.md](./monolith-control-plane-docker.md): why Windows paths must be relocated offline, the relocation tool, and CLI authentication state under `/data/home`.
- [cli-relogin-runbook.md](./cli-relogin-runbook.md): provider sign-in on an execution host.
- [`scripts/migration/relocate-workspace-paths.mjs`](../../../scripts/migration/relocate-workspace-paths.mjs): the relocation tool the script runs with a generated mapping.

## Modes

The moved networked stack can opt into the Quality Studio compose profile after the move. See [Quality Studio profile](./studio-website.md#quality-studio-profile) for the sibling hostname, read-only runner checkout mount, secret-provider setup, and `docker compose --profile quality up -d`. The rehearsal stack remains Studio-only unless Quality Studio is deployed for an integration acceptance run; its loopback listener is `127.0.0.1:18443`.

| Mode | Stable | What happens |
|---|---|---|
| `--dry-run` (default) | keeps running | Inventory, path mapping, credential checklist, and server preflight. Nothing is written on either host except the local state directory. |
| `--transfer` | keeps running | One transfer pass into server staging. Repeat it as often as you like. Each pass sends only the delta. |
| `--rehearse` | keeps running | Transfer pass, then a separate Compose project (`studio-move-rehearsal`) on `127.0.0.1:18443` against a copy of staging, smoke checks, teardown. |
| `--apply` | stopped | Stops Stable, sends the final delta, switches the server stack to the relocated copy, checks it, and prints the rollback command. It runs once: a second apply needs `--force`. |

Run the script on the workstation from Git Bash or another POSIX shell. It needs Git, GNU tar, gzip, curl, ssh, and Node. The server needs Docker Compose 2.24 or later (the rehearsal override uses `!override`), Git, Node, and curl. The workstation workspace is only read. `--workspace` is required in every mode. `--devspace` is required for `--apply`. It names the folder that holds `agent-taskboard-stable`, `start-stable.sh`, and `stop-stable.sh`. On the workstation the workspace (`C:\Projects\agent-taskboard-workspace`) and the devspace (`C:\Projects\agent-taskboard-devspace`) are siblings, so neither is derived from the other. `MOVE_WORKSPACE` and `MOVE_DEVSPACE` set the same values. The dry run reports the Stable checkout, guard, and maintenance marker it derived from `--devspace`, or says why `--apply` would refuse. Further options: `--server` (SSH alias, default `agent-runner-01`), `--server-root` (default `/srv/agent-studio`), `--state-dir` (default `<workspace>.move-state`), `--extra-mapping`, `--rehearsal-port`, `--rehearsal-subnet`, `--yes`, and `--force`. `--help` lists them.

## What moves and how

The inventory classifies every workspace file by area (`.metadata` attempt authority and other metadata, `results`, `attachments`, `logs/bus` and other logs, `.runtime`, `.orchestration-*`, `.security`) and by Git state (tracked, tracked but modified, untracked). It prints the size of each area, every registered project with its absolute storage, repository, and root paths, and the planned mapping.

- Git history: the server clones the workspace from its own remote. The workstation then pushes its `HEAD`, every local branch, and `refs/agent-studio/*` to the server, including commits the remote does not have yet. The staging checkout stands on the workstation's branch at its `HEAD`.
- Untracked state and modified tracked files: a streamed `tar | gzip | ssh` archive. A content digest in the state manifest makes later passes send only new and changed files and remove files that disappeared, even when size and modification time are unchanged. Modified tracked files and deleted tracked files are handled again on every pass because the Git reset restores them.
- Every registered `StorageLocation` outside the workspace is transferred as its own delta root, even when it lies inside a cloned checkout. This includes projects with no `RepositoryPath`. The script screens each file for credentials and tokens, keeps a separate manifest per project, and stages it at `<server-root>/move-staging/storage/<project-id>`. Rehearsal and apply copy it to `<data>/projects/.task-storage/<project-id>`, which the API container sees at `/data/projects/.task-storage/<project-id>`. The generated mapping points to that copy. A missing source folder blocks the move; `--extra-mapping` cannot substitute for the task files.
- The inventory counts the cards of every project (folders with `task.json` or `job.json`, not counting `results`, `attachments`, `logs`, or `test-results`) and writes them to `cards.tsv` in the state directory. The rehearsal compares them with its copy, and apply compares them with staging before it stops the server stack and again with the switched data directory. A difference for any project stops the run and names the project and both counts. A server-side call never reads the workstation's standard input unless it streams data, so a loop over plan files cannot lose its remaining lines (1 November 2026: only the first task storage root arrived).
- Never copied: credential-shaped files (`.git-credentials`, `auth.json`, `.credentials.json`, `oauth_creds.json`, private keys, `.env` and `*.env` files such as `runner.env`, `*.token`, `.npmrc`, `.netrc`, GitHub CLI `hosts.yml`, Copilot `apps.json`, Docker `.docker/config.json`), any file that would travel in the archive and contains a known token shape (GitHub, Anthropic, OpenAI, AWS, Google, Slack, and npm tokens, private key blocks, URLs with a password), and transient files (`*.tmp`, relocation backups). The inventory lists each exclusion with its reason. Every pass screens the archive candidates again while computing their content digests. Files that are already in the workspace's Git history still arrive through Git.
- A file sent in an earlier pass that is excluded now, for example because a token appeared in it, is removed from staging. An excluded modified tracked file keeps its committed version on the server, and the inventory says so.
- A token hit in non-disposable root state or any task folder, including an external `StorageLocation`, is a blocking `token-in-state` issue. Disposable `.runtime`, `logs`, and `.logs` files with token hits are excluded and reported. Without a blocked state file the server's attempt authority, orchestration records, or task folder would be incomplete. Remove the token from the file, then run the pass again. If the hit is harmless, for example a test fixture in a task log, accept it instead (see below).
- Accepted token hits: when token hits are the only blocking issues, `--transfer`, `--rehearse`, and `--apply` list each one and ask `Type "accept" to continue`. Answering `accept` appends the hits to the accepted file and repeats the inventory, so the pass goes on. During `--apply` this keeps the outage window: a new harmless hit found after Stable stopped no longer restarts it. Any other answer, or `--yes`, stops as before. The accepted file is `MOVE_ACCEPTED_TOKEN_HITS`, by default `<state-dir>/accepted-token-hits.tsv`. Each line is `<shape><TAB><path>`, with the path relative to the workspace or, for external task storage, prefixed with the storage root. `<state-dir>/token-hits.tsv` holds the current hits in that format. A different token shape in an accepted file blocks again.
- `MOVE_SKIP_DIRS` leaves workspace folders out of the scan, as colon-separated relative paths (for example `.claude/worktrees`).
- Repository URLs lose embedded credentials before they are logged, written to `checkouts.tsv`, or passed to the server. HTTP(S) URLs drop the whole user part and ssh URLs drop the password. Existing staging clones get the stripped URL on the next pass.
- `.security/access-state.json` (Studio accounts and sessions) is copied. Every server-side step runs with `umask 077`: archive extraction, clones, the history push, the rehearsal copy with its owner login, cookies, and runner credential, and the apply copy. Staging is mode 700 and `.security` stays owner-only (700, files 600). A successful apply removes staging. The rehearsal owner password and the one-time bootstrap and enrollment codes reach their JSON payloads on stdin, never on a command line. Treat the server data directory as credential material.
- Project checkouts are cloned, not copied. Each checkout outside the workspace becomes `/data/projects/<name>`, cloned on the server from the project's repository URL (the registry `repo` URL, otherwise the workstation checkout's `origin`). Its task storage is copied separately, even when it is untracked beneath that checkout. Other uncommitted work in workstation checkouts stays there.
- A fresh clone holds only the remote's branches, so every pass also pushes each workstation checkout's refs into its staging clone: `refs/agent-studio/*` (integration lanes with unpublished commits, batch candidates, backups) as they are, and every local branch at the workstation's commit, including branches the remote lacks. A local branch that also exists on the remote tracks it. Refs deleted on the workstation since an earlier pass leave staging too.
- The clone then stands on the project's integration branch, not on the remote's default branch: the `IntegrationBranch` from `project-settings.json` in the workspace, otherwise the branch the workstation checkout has checked out. When the projects that share a checkout configure different branches, the workstation's branch is used. A configured branch that neither the workstation nor the remote has stops the pass. The inventory prints the branch of each checkout.
- A project without `RepositoryPath` or `RootPath` whose task storage is `<repo>/.orchestrator/jobs` gets its repository from that path, as `ProjectRepoResolver` derives it. This counts only when the derived folder is a Git checkout on the workstation. The move moves that storage to `/data/projects/.task-storage/<id>`, which would break the link. So the derived checkout is cloned like any other. After relocation, rehearsal and apply write its `/data/projects/<name>` path into the project's `RepositoryPath` in `.metadata/projects.json` (and its `.bak`). The inventory names each project it links this way. Projects with an explicit `RepositoryPath` keep it.
- Repository visibility travels with each project (AGT-3408). An explicit `RepositoryVisibility` already travels inside `project-settings.json`. For a project without one, the workstation probes its repository URL with an anonymous `git ls-remote` (every credential helper, prompt and global Git config off; a GitHub ssh remote is probed over https): a repository that asks for credentials is `private`, one that answers is `public`, and a network error or an ssh remote on another host stays unknown. The inventory prints each project's visibility and its source and writes the probe results to `visibility.json`. Rehearsal and apply write them into the server copy's `project-settings.json` after relocation and never overwrite a value a project already has. An unknown visibility is left unset: on the server the GitHub App's report decides, otherwise it is public.

Staging on the server (`<server-root>/move-staging`) always holds the raw transferred state. Relocation only ever runs on copies of it, so the delta logic stays valid across passes.

## Local state outside the workspace

The API also keeps machine-local state in its local data directory: `%LOCALAPPDATA%` on the workstation, `~/.local/share` (or `$XDG_DATA_HOME`) on Linux. In the server stack that is `/data/home/.local/share`, which is `<data>/home/.local/share` on the host. `setup.sh` creates it, and the API creates it at startup if it is missing. If the API cannot create it, it refuses to start and logs `local-state-startup-failed` with the path. Releases before AGT-3401 could write this state below `/app` in the container layer when the folder was missing. The first start of a newer release moves such state into `<data>/home/.local/share` once and logs `local-state-migrated` for each entry. An entry that already exists at the new location is kept and the old copy stays in place.

The move script does not transfer this directory. Most of it is bound to the instance or is a cache:

| Folder below the local data directory | Holds | On a move |
|---|---|---|
| `agentstudio/instances/<instance id>/` | Batch gate store and leases, pull gates, batch push reservations, claimed gate canary ledger, daily [improvement lists](../improvements.md) | Not carried. Let open batch gates and pull gates finish before `--apply`. The improvement lists start again with the first day on the server. |
| `agentstudio/remote-gate-runs/<installation hash>/` | Remote gate run records | Not carried. They are scoped by the installation directory, which also changes. |
| `agentstudio/post-merge/` | Post-merge run state and incidents per project | Copy it into `<data>/home/.local/share/agentstudio/post-merge` before the first server start to keep open post-merge incidents. Otherwise the server starts without them. |
| `agentstudio/gate-results/` | Gate result cache | Optional. Without it, the first gate on each SHA runs again. |
| `agentstudio/batch-gates/`, `batch-gate-leases/`, `ref-mutation-leases/`, `source/cache/` | Default stores, leases, and the pull gate source cache | Not carried. Leases expire, and caches rebuild. |
| `agent-taskboard/` | Claude and Codex model catalog caches. Without a `TaskRepository`, it also holds quota caps, fallback preferences, and model routing state. | Not carried. The server sets `TaskRepository`, so those settings travel with the workspace. |

The instance id is the first 20 hex characters of a SHA-256 digest. The digest covers the API content root and the task repository path. A move changes both (the workstation's Stable checkout and workspace become `/app` and `/data/workspace`), so the server gets a new, empty instance folder. Copying the workstation's `instances/<old id>` folder would not be read. This is why in-flight batch gate state must reach a terminal state before the switch and is never carried across. A later change of the content root or the `TaskRepository` path on the server has the same effect.

Copying staging into the data directory and handing it to UID 10001 gives every file a new inode, ctime, and owner. The first Git command in such a copy would re-hash every tracked file (85,000 in the workspace) while holding `.git/index.lock`. On 1 November 2026 a killed `git add` left that lock behind. Rehearsal and apply therefore refresh the index of the workspace and of every checkout after the ownership change and before the stack starts. They run `git update-index -q --refresh` as the service user in a one-off `api` container (`docker compose run --rm --no-deps`).

## Credentials

The move never copies a login. The inventory reports which of these exist on the workstation and the replacement for each:

| Credential | Replacement on the server |
|---|---|
| Claude, Codex, Gemini, Copilot CLI logins | Sign in inside the server stack, for example `docker compose exec api claude`. State persists in `<data>/home`. |
| GitHub CLI token | `gh auth login` on the server with a token scoped to the server. |
| Workstation SSH keys | A new key in `<data>/home/.ssh`, registered as a deploy key. |
| Git Credential Manager entries | Never exported. The server gets its own deploy key or fine-grained token. |
| Remote runner credentials | Stay on their hosts and stay valid with the moved access state. Point each runner at `https://robert.omgai.dev` after apply. |

Two server identities need Git access, and neither sees the other's credential:

- The operator account on the server host clones the workspace remote and every project repository into staging before the first transfer pass. It uses its own `~/.ssh` key or Git credential store.
- The API container pushes workspace evidence and works in the checkouts after the switch. It runs as UID 10001 with `HOME=/data/home`, so it reads only `<data>/home` on the host. The host operator's credential is not visible inside the container. Give the container its own credential there before `--apply`:
  - SSH remotes: put a deploy key with write access in `<data>/home/.ssh/id_ed25519`, the host keys in `<data>/home/.ssh/known_hosts`, and, if needed, a `config` with `IdentityFile ~/.ssh/id_ed25519`.
  - HTTPS remotes: write a fine-grained token to `<data>/home/.git-credentials` (`https://<user>:<token>@github.com`) and set `[credential] helper = store` in `<data>/home/.gitconfig`.

  Make the files owned by UID 10001, with the directory at 700 and the key and credential files at 600 (`sudo chown -R 10001:10001 <data>/home`). Apply already sets UID 10001 ownership on `<data>/home`. The URLs the move stores carry no credentials, so the container always authenticates with this credential. After the switch, check it with `docker compose exec api git -C /data/workspace push --dry-run`.

## Prepare the server

1. Copy `deploy/compose/monolith-networked` of the release you will run to `<server-root>/stack` on the server.
2. Configure the internal OCI namespace and target identity described in [internal artifact delivery](./networked-deploy.md#internal-artifact-delivery). In the stack directory run `bash setup.sh --cloudflare <version> robert.omgai.dev <server-root>/data` as the operator account with Docker access. `--cloudflare` writes `STUDIO_CADDYFILE=./Caddyfile.cloudflare`, `STUDIO_PUBLIC_CLOUDFLARE_EDGE=true`, and `STUDIO_RESTART_POLICY=on-failure` to `.env`, so the edge accepts only Cloudflare peers that present the origin certificate (step 4). Add `--allow-direct-origin` only for an owner recovery as described in [studio-website.md](./studio-website.md#owner-recovery-when-cloudflare-access-is-unavailable). The moved access state replaces the installer owner code. The code is needed only when the workstation had no accounts. Setup also creates the secret store key (step 3).
3. Secret store key. Setup writes 32 random bytes in base64 to `<server-root>/stack/keys/secrets.kek`, mode 600, owned by UID 10001, and records the path as `STUDIO_SECRETS_KEY_FILE` in `.env`. Compose mounts that file read-only into the API container and points `Secrets__KeyFile` at it. To keep the key elsewhere, set `STUDIO_SECRETS_KEY_FILE` to an absolute path before running setup; setup refuses a path inside `<data>`. Setup keeps a key file that already exists. Without the variable Compose refuses to start the stack.
   - Moved secrets: the move copies the workspace's `.security/secrets`, and those items open only with the workstation's key. If the workstation holds secrets, copy its key over the generated one before the rehearsal: `%LOCALAPPDATA%\AgentStudio\keys\secrets.kek` by default, or the file named by `Secrets:KeyFile`, or the base64 value of `AGENT_STUDIO_SECRETS_KEK`. Copy it through SSH and install it with `sudo install -o 10001 -g 10001 -m 600 <copied-key> <server-root>/stack/keys/secrets.kek`, then delete the copy. Otherwise the Secrets page lists the moved items under `unreadable` with `key-unavailable`, and no new secret can be stored. The rehearsal copies `.env`, so it mounts the same key.
   - Backups: back up `<data>` as [studio-website.md](./studio-website.md#backup-and-restore) describes. The key must not be part of that backup. Keep one copy of the key in a separate place, for example a password manager or offline media, read with `sudo cat <server-root>/stack/keys/secrets.kek`. A restore needs the data and the same key: the sealed secrets in `<data>/workspace/.security/secrets` reveal nothing without it, and without it they cannot be opened again.
   - Check: Studio checks that the secret store can write before it sends the owner to GitHub to create the GitHub App. A missing or unreadable key fails there with `secret-store-unavailable` and the reason, and nothing is created at GitHub.
4. Origin certificate. In Cloudflare, set up [zone-level Authenticated Origin Pulls](https://developers.cloudflare.com/ssl/origin-configuration/authenticated-origin-pull/set-up/zone-level/) with a leaf client certificate from an account-specific private CA, never the shared global certificate. Upload the leaf certificate and its key to Cloudflare. Place exactly one issuing CA certificate at `<data>/origin-pull/ca.pem` with mode 644: the edge container runs without the right to read files other users cannot read. Keep the public leaf certificate at `<data>/origin-pull/leaf.pem` for expiry monitoring, without its key. Then run `bash check-edge-config.sh <server-root>/stack`.
5. Firewall. From `<server-root>/stack`, run `sudo bash install-cloudflare-docker-firewall.sh` and `sudo bash apply-cloudflare-docker-firewall.sh` before the stack starts. The rules in Docker's `DOCKER-USER` chain admit only Cloudflare's ranges to the edge on ports 80 and 443; ufw alone does not filter Docker-published ports. The boot unit starts the website after the firewall. Verify with `iptables -S DOCKER-USER`, and check that a direct `curl --resolve robert.omgai.dev:443:<origin-ip> https://robert.omgai.dev/` fails. Re-run both scripts after `update-cloudflare-ips.sh` changes the ranges.
6. In Cloudflare, create an A record only (no AAAA), use SSL/TLS mode Full (strict), and make sure the edge can obtain its certificate. Caddy's ACME challenge must reach the origin.
7. Memory. `STUDIO_API_MEMORY_LIMIT` in `.env` sets the API container's memory limit; the default is `20g`. .NET limits its heap to 75 % of the container limit, and 8 GB stalled the API on a real workspace. Lower it only on a host that cannot spare the memory. On a runner host, `compose.runner-host.yaml` keeps this limit and adds the 1-GiB reservation.
8. Give the server its own Git credentials (see above): one for the operator account, for the transfer, and one in `<data>/home`, for the API container.

## Procedure

```sh
cd /c/Projects/agent-taskboard-devspace/agent-taskboard-stable
set -- --workspace /c/Projects/agent-taskboard-workspace --devspace /c/Projects/agent-taskboard-devspace
sh scripts/migration/move-studio-to-server.sh "$@"                 # dry run
sh scripts/migration/move-studio-to-server.sh --rehearse "$@"      # any time before the window, Stable keeps running
sh scripts/migration/move-studio-to-server.sh --apply "$@"         # in the outage window
```

1. Dry run. The run refuses before it plans anything when neither `.metadata/projects.json` nor its `.bak` under `--workspace` holds a readable registry; check the `--workspace` path. Resolve every blocking issue it prints. Check the integration branch printed for each checkout. `missing-repository-url` means a checkout has no usable remote: add a `repo` URL to the project. `missing-storage-root` means the workstation cannot read a registered task folder: restore or correct that source folder before transfer. `unmapped-path` means a non-storage registry path lies outside the workspace and every checkout: pass `--extra-mapping FILE` with a JSON object such as `{"G:\\Elsewhere\\root": "/data/projects/demo/root"}`. `token-in-state` means a state file holds a token: remove the token from that file, or accept the hit when a later pass offers it.
2. Rehearse. The rehearsal copies staging, relocates paths (it fails on any unresolved Windows path and leaves the report in `<server-root>/move-bin/relocate-report.json`), disables Git pushes in the copy, starts the stack with `WorkspaceEvidence__Push=false` under a private hostname on the loopback port, and checks health, sign-in, a board read, and one runner claim. The claim uses a runner credential enrolled for the test and reports zero free slots, so it authenticates without leasing a card. By default the copy's access state is validated and set aside, and a disposable test owner is bootstrapped. To sign in with an existing owner instead, set `MOVE_REHEARSAL_OWNER_USERNAME` and `MOVE_REHEARSAL_OWNER_PASSWORD`. The login is passed on stdin. On failure the last Compose logs are kept in `<server-root>/move-bin/rehearsal-failure.log`. Teardown verifies that the rehearsal stack stopped before removing the copy. If shutdown fails, the command fails and keeps the copy for inspection. A later rehearsal stops any prior rehearsal stack before replacing that copy.
3. Apply. `--devspace` must hold `agent-taskboard-stable/api.sh` and `start-stable.sh`; otherwise apply refuses before it stops anything. Every Stable path comes from it: the checkout `<devspace>/agent-taskboard-stable`, `stop-stable.sh` and `start-stable.sh`, the maintenance marker `<devspace>/.stable-maintenance` (the `${ROOT}/.stable-maintenance` that `watchdog-stable.sh` honours, override with `STABLE_MAINTENANCE_FILE`), and the guard. The script computes the guard exactly as `api.sh` does, as `.studio-moved-to-server` in the parent of the stable checkout. Stable's `api.sh` must honour the guard; otherwise apply refuses. The script asks for confirmation (`--yes` skips it) and notes whether `MOVE_STABLE_HEALTH_URL` (default `http://127.0.0.1:5031/healthz`) answers. It then sets the maintenance marker and the guard, runs `stop-stable.sh`, and verifies that Stable no longer answers. It repeats the inventory and sends the final workspace and task-storage deltas. If that inventory finds new token hits and nothing else, it asks whether to accept them (see above). Answer `accept` to keep the window, or anything else to stop and restart Stable. On the server it runs the relocation dry run against staging and refuses on any unresolved path. It then stops the stack and verifies that no container is still running, restarting, or paused. Only then does it move the previous `workspace` and `projects` aside as `*.pre-move-<UTC stamp>`, copy staging into the data directory, relocate paths, write the derived `RepositoryPath` values, set UID 10001 ownership, refresh the Git indexes, and start the stack. It checks `https://robert.omgai.dev/api/auth/status` locally and expects the moved accounts, then writes `<server-root>/moved-to-server` and removes staging. Stop every other writer to the workspace, such as a dev backend, before you apply.

   A failure before the server switch (a blocking issue in the final inventory, a failed transfer, unresolved paths in staging, or a server stack that would not stop) leaves the live server data untouched. The script restarts Stable with `DETACH=1 start-stable.sh` only when two things hold. First, this run found neither a server marker nor a guard. Second, Stable answered before the stop. It then also lifts the guard and the maintenance marker it set. In every other case Stable stays stopped and the guard stays in place, because the server may be the live Studio. This applies, for example, to `--force` after a completed or failed apply. The script then prints the rollback command. If the server fails after the first data move, the server side stops the stack again, so no half-switched Studio serves. Stable stays stopped behind the `status=switching` guard, and the script prints the rollback command.

## Guards against two Studios

Two Studios against the same remotes and runners would race each other. After apply, three things keep Stable down:

- The maintenance marker stops `watchdog-stable.sh` from restarting the backend. The script removes it on rollback only if it set it.
- The guard `<devspace>/.studio-moved-to-server` makes `api.sh start` in the stable checkout refuse. `start-stable.sh`, the watchdog, and the Update Service all start the backend through it. The guard records `status=moved` (or `status=switching` while an apply runs), the server, and the time.
- The server marker `<server-root>/moved-to-server` and any guard, `status=moved` or `status=switching`, make another `--apply` refuse before it stops anything. A second apply would replace the live server data with the old workstation snapshot. After a failed switch, the server may still hold the half-switched data. `--force` overrides the marker and the guard. Use it only to discard the server's state on purpose, for example to move again after a rollback. With `--force`, a pre-switch failure never restarts Stable.

## Rollback

Apply prints the rollback command, and prints it again if a step after the server switch fails:

```sh
ssh agent-runner-01 'docker compose --project-directory /srv/agent-studio/stack stop' && rm -f '<devspace>/.studio-moved-to-server' '<devspace>/.stable-maintenance' && DETACH=1 '<devspace>/start-stable.sh'
```

Order matters: stop the server stack first, then lift the guard, then start Stable. `DETACH=1` starts Stable in the background, as the Stable updater does. The command lists `.stable-maintenance` only when this apply set it; a marker that was there before stays until you remove it. The workstation workspace was never modified, so Stable resumes from the exact state it had when it stopped. Work done on the server after the switch is not carried back. Never run both instances against their copies at the same time. The server keeps `moved-to-server` after a rollback, so moving again later needs `--apply --force`.

For a forced apply, the script also prints the server snapshot names `<data>/workspace.pre-move-<stamp>` and `<data>/projects.pre-move-<stamp>` if the data move began. Resolve `<data>` from `STUDIO_DATA_DIR` in the stack `.env` before restoring a previous server copy.

## After the move

Sign in at `https://robert.omgai.dev`, complete the credential replacements, point remote runners at the new URL, and keep the state directory until the old setup is retired. Check that `<data>/home/.local/share` exists on the host and that `docker compose logs api` reports `local-state-root /data/home/.local/share`. Backups, updates, and stopping the stack follow [studio-website.md](./studio-website.md). The backup scope there includes `<data>/home` and so the local state.

### Readiness report

The server checks itself shortly after start, every five minutes, and on **Recheck** (AGT-3412). The report is the first section of the Environment view (Operations / Live environment): one line per check, with its state, what it means, and the exact remedy. Passing lines are hidden behind **Show N passing**. The checks:

| Check | Line per | Fails or warns when |
|---|---|---|
| `git-identity` | server | `user.name` or `user.email` is missing for the service user. The API image sets both in `/etc/gitconfig` (`Agent Studio`, `studio@agent-studio.invalid`); a `--global` identity in `/data/home` wins. |
| `committer-identity` | server | a real `git commit-tree` in a scratch repository fails, the way direct merges failed with `Committer identity unknown` on 1 November 2026. |
| `data-volume` | workspace, home, each checkout | the folder is missing or lies in the container layer instead of a mount (`/proc/self/mountinfo`). |
| `state-writable` | workspace, home | Studio cannot create and remove a probe file. |
| `git-locks` | workspace, each checkout | a Git lock file is older than 10 minutes. |
| `gate-worker` | server | no pull gate worker sent a heartbeat in the last 2 minutes and the SSH gate host is unreachable or not configured. |
| `execution-host` | each enrolled host | the host never contacted the server or was not seen for 10 minutes; a warning when no host is enrolled. |
| `repository-visibility` | project | the visibility is not recorded. |
| `app-coverage` | project | the GitHub App is not connected, not installed on the repository, or its installation is not adopted. |
| `integration-branch` | project | the checkout is missing, no integration branch is set and `origin/HEAD` is unknown, or `origin/<branch>` is absent. |
| `integration-lane` | project | `refs/agent-studio/integration/<branch>` is missing, as in a fresh clone. |

Reads never start Git: the page and the move tool read the last computed report, and every Git fact stays cached for a minute per repository, so a recheck runs Git at most once per repository per minute. Operators read the report at `GET /api/system/readiness` and recheck with `POST /api/system/readiness/refresh`. Inside the API container, `curl -H "Host: $STUDIO_DOMAIN" http://127.0.0.1:5031/healthz/readiness` returns the same report; that route answers loopback callers only.

The report carries `computedAt` (null until the first collection finished), `state` (`pending`, or the worst line state), the `failing` and `attention` counts, and `checks`. Each line in `checks` has these fields; an optional field is `null` when the line has nothing for it, and a passing line has no remedy, command, action, or config entry:

| Field | Meaning |
|---|---|
| `id`, `title` | The check from the table above and its display name. |
| `scope`, `subject` | `server`, `project`, or `host`, and the folder, project, or host the line is about. |
| `state`, `meaning` | `pass`, `unknown`, `warn`, or `fail`, and what that state means for the installation. |
| `remedy` | The fix as prose. It never starts with a command or an HTTP verb. |
| `command` | Optional (AGT-3580). Shell steps only, one per line, for a fix without a UI equivalent. The Environment view shows it as a copyable detail, the move tool prints each line as `$ <step>`. |
| `action` | Optional (AGT-3580). A typed `RemedyAction` (`kind` `route`, `setting`, or `api`, a `target`, and `project`) that the Environment view renders as a link to the owning setting. `repository-visibility` and `integration-branch` open their project setting. |
| `configEntry` | Optional (AGT-3580). An entry the remedy adds to a configuration file: `file` (relative to the stack directory), `section` (a dotted key path in that file), and `text` (the entry as written into the file). Today only `data-volume` sets it, with the volume line for `services.api.volumes` in `compose.override.yaml`. It is never part of `command`: the Environment view shows it as a copyable *Config entry* labelled with file and section, and the move tool prints it as `add to <file> under <section>:` followed by the entry, without a `$` prefix. |

`ServerReadinessPolicyTests` pins the `data-volume` config entry and that its text never appears in `command`; `scripts/migration/readiness-report.test.mjs` pins the move tool output.

`--apply` reads this report after the switch and prints every line that is not ready, failing lines first, each with its remedy. It keeps the report in `<server-root>/move-bin/readiness.json`. A failing check does not undo the move. `--rehearse` prints the report of the rehearsal stack the same way; there, missing hosts and disabled pushes are expected.

## Tests

`node --test scripts/migration/move-studio-to-server.test.mjs` covers inventory classification, mapping generation, delta selection, card counting, the credential and token screen, accepted token hits, inventory exit codes, URL credential stripping, repository derivation, integration branches, and registry updates. `sh scripts/migration/move-studio-to-server.test.sh` runs against local repositories with fake `ssh`, `docker`, and `curl`. The workspace and the devspace are siblings, as on the workstation, and a copy of `api.sh` stands in for Stable. The suite covers:

- refusal without `--workspace`, and the dry run with and without `--devspace`;
- three transfer passes, including file additions, removals, and a file that gained a token;
- a blocking token in orchestration state that an empty answer or `--yes` does not accept, and a reviewed token accepted during apply;
- an unpublished integration branch commit, integration lanes, backups, a local-only branch, and deletion of a lane after transfer;
- a checkout derived from `.orchestrator/jobs`, cloned on the workstation's branch and linked through `RepositoryPath` after apply;
- task storage inside a checkout and outside every checkout, four external roots in all, each with its own delta;
- a missing card in staging, which stops rehearsal before its stack starts and apply before the server stack stops;
- rehearsal sign-in, enrollment, teardown, failure logs, and index refresh before the stack starts;
- apply guards, safe restart rules, a failed switch, rollback, a successful apply, and a refused re-apply;
- the readiness report after rehearsal and apply, including failing checks and their remedies.

`node --test scripts/migration/readiness-report.test.mjs` covers the report formatting.

No real host is contacted.
