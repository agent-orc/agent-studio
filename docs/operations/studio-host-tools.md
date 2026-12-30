# Studio deploy and runner host tools

| Use | Command from the installed stack directory | Success means |
| --- | --- | --- |
| Before switching a release | `sudo ./preflight-start.sh IMAGE-TAG [DEADLINE-SECONDS [--then-live]]` | The candidate API passed its image health check against the installation's data and cleanup succeeded. The line `reverse-start` says whether the live version can read the data afterwards. With `--then-live`, success also means that it can. |
| Inspect owner pages or compare two releases | `sudo ./shadow-studio.sh start [IMAGE-TAG]` | The API is healthy. The web container is healthy if its image defines a health check, or running if it has none. Forward the printed web address over SSH. |
| Recover runner disk space between attempts | `sudo env RUNNER_WORKDIR="$RUNNER_WORKDIR" ./prune-prep-runs.sh PROJECT` | The sweep completed for that project's preparation cache. |

Install the three executable scripts and `studio-copy.py` together from the release's `deploy/compose/monolith-networked/` directory. Use a trusted, operator-controlled installation directory. Each script accepts `--help`. Use Linux and Python 3.12 or newer. The two Studio tools need root, a local Docker Engine with Compose, util-linux mount tools including `findmnt`, and an overlayfs-compatible scratch filesystem. The shadow also needs the system systemd manager. The prune tool runs on the runner host and works independently of Docker.

## Configuration and isolation

The Studio tools run `docker compose config` in their installed directory. Set `STUDIO_STACK_DIR` to use a separate installed stack, including its normal Compose files, overrides and environment. The tools identify the API by its `TaskRepository` setting and the web service by its Caddyfile mount and dependency on that API. Use `STUDIO_COPY_API_SERVICE` and `STUDIO_COPY_WEB_SERVICE` for custom service names when discovery is ambiguous. A supplied tag selects the configured repositories, including registries with ports. Stage the corresponding images locally first. With no tag, the shadow uses the exact image IDs of the running API and web services, including digest-pinned releases.

Each tool gets separate private scratch under `/var/lib/agent-studio-copies`, scoped to the stack directory. Set `STUDIO_COPY_STATE_DIR` to a root-owned, mode 0700 directory on another disk if needed. Use the same stack and scratch settings for subsequent commands. Keep scratch outside the three data directories. Workspace, projects and home are mounted with the live bind sources as overlay lower directories. The API writes into disposable upper directories. The live service continues to change the lower directories, so this view can span different moments in time. Use the backup procedure for a consistent recovery copy. [Studio backup and restore](setup/studio-backup-restore.md)

The copy receives the configured secret-store key file and, if declared as a bind, `/app/appsettings.Local.json`, both read-only. Other live mounts, including backup destinations, host CA, Operations principal files and the live API temp directory, are omitted. Both copies share host CPU, memory and disk with production. Production records and the key that decrypts stored secrets are readable inside the copy. Use trusted release images. Docker administrators and processes with access to the internal bridge remain inside the host trust boundary.

The API environment file contains the single-line values Compose resolves for the API. These include its security profile, allowed hosts, public domain, edge and trusted proxy settings, installer bootstrap code, workspace and home paths, Operations and remote gate settings, backup settings and key-file paths. Installation-specific variables may contain credentials directly. Unset and multiline values are skipped. The tools write the file with mode 0600 inside a mode 0700 run directory and unlink it as soon as Docker starts the API. They keep Compose output and the environment out of their logs. Docker retains the container environment until removal, so restrict access to the Docker daemon.

## Release preflight

Run the command before switching traffic. Its default health deadline is 240 seconds. A deadline of zero samples health once. The API has no network interfaces beyond loopback, a 12 GiB memory limit and six CPUs. Use the timing to spot startup work that grows with the production card count. Calls to runners, providers and remotes cannot succeed. Edge routing, frontend behavior and external dependencies need their own checks.

The tool prints bounded recent API logs, startup phases and memory use. Its private per-tag log lives under the preflight scratch directory. A completed probe ends with a line such as `result=healthy seconds=37`. The other results are `unhealthy` for a deadline or tool failure and `exited` for a stopped API. Exit 0 allows the switch. Exit 1 means the health probe failed, 2 covers input or admission, and 3 covers setup or teardown. Use the process exit status in the deploy job. A busy mount leaves its scratch intact and makes cleanup fail. After resolving the busy mount, rerun preflight to reclaim the stopped session.

A failed container health inspection reports `unknown` in shadow status. Preflight, shadow startup and the shadow watchdog check again on the next poll. Preflight reports `unhealthy` if its deadline expires before it can confirm health or exit.

### API startup phases

Read the `startup-phase` lines in order. Each records elapsed milliseconds and an outcome. Checkpoints such as `bootSweeps` include their named children. The member naming settings load in parallel with the folder checks, so adding every line double-counts work.

1. The host loads client identities and prepares the state folders. It restores interrupted project changes, clears integration locks and bootstraps the registry. `TaskAccessHost.Boot` starts the shared live and archive index. `BoardIndex.FirstPublication` waits for it when a saved board let boot return early. The lane maps reuse unchanged rows and reread changed files.
2. Before a worker can claim or move a card, startup repairs routing and keys, supersedes obsolete review attempts, reconciles pending intents, adopts surviving processes, recovers interrupted runs and drains retired lanes. Historical wiki reads and log rotation precede CLI reattachment. An exception in review cleanup, intent reconciliation or run recovery stops startup and records the failed phase. `BoardIndex.RecoveryPublication` includes the resulting changes.
3. The `wiring:` checkpoints cover notifications, bus projections, transitions, CLI events, process recovery and runner status. Named spans isolate workbench snapshots, CLI reattachment and orphan cleanup. Skill publication and endpoint registration precede `Board.GroupedWarmup`. It fills the default grouped response through the same signature and shared build as the first requests. A changed project scope, view or generation uses its own signature.
4. `HostStart` covers hosted services and listener startup. The loopback container probe requires a published board. Compare the process start with `Now listening`, then time the first `GET /api/tasks/grouped` through the final response byte.
5. On application start, one worker waits for the shared publication and runs the `repair:` phases in order. Git attribution holds integration and push admission until its repairs end. Duplicate ID warnings, the pickup hold report and historical Result repair follow with no admission hold. If a repair fails, the host records the phase and the exception, releases its admission and starts the next repair. `startup-phases-finished` includes this queue.

### Start of the live version on the same copy

When the candidate is healthy, the tool checks the way back. It writes one card through the candidate's API on the copy, stops the candidate, starts the image of the running API container on the same copy, and reads the card. The live version must also log at least as many workspaces and projects as the candidate did. The deadline applies to each start. Writing and reading have 60 seconds each. The line before the last one gives the result, for example `reverse-start=healthy seconds=41`. The [deploy runbook](setup/studio-deploy.md#way-back-on-the-copy) lists all results. Without `--then-live`, the exit status and the `result` line describe only the candidate, so read both lines before a switch. The `reverse-start` line is missing when the candidate itself failed.

With `--then-live` the way back decides too. If its result is `healthy`, the output also has `reverse=healthy seconds=N` before the `reverse-start` line. With any other result, that line is `reverse=no-way-back`, the final line is `result=no-way-back seconds=N`, and the exit status is 1. The seconds of the final line are those of the candidate. If there is no running live container, the tool stops with exit status 2 before it makes a copy. [`studio-deploy --server-only`](setup/studio-deploy.md#switch-only-the-server) uses this option.

The copy keeps the live security profile, which answers no request without a credential. Therefore the tool adds a service account with a random token to the access state of the copy before the first start. It has the role `developer` and expires after one hour. The live access state does not change. The token is not logged, is not passed as a command argument, and is removed with the copy. The tool calls the API with `curl` inside the container, because the copy has no network.

After the mounts, the tool reads the mount options of each overlay and stops if a live directory is not its lower, read-only layer. SIGTERM, SIGHUP and SIGINT remove the copy and its containers. After a SIGKILL or a power loss, the next preflight removes them.

## Screenshot through an SSH forward

The shadow uses an internal Docker network and publishes no host port. The web server shares the API's network namespace and proxies to its loopback listener. For this copy, the local security profile supplies the owner view. The tool removes the production trusted proxies and bootstrap code, disables public edge mode, accepts the forwarded browser host and sets the domain to localhost. The internal request has no authenticated production edge or public client address, and this disposable session has no use for an installer credential. The live site's access policy continues to apply to the live site. The shadow exercises local owner workflows. Public sign-in, MFA, proxy policy and remote effects require separate verification.

Run the following in a shell on the **operator workstation** with an SSH host alias, permission to run the installed scripts via `sudo -n`, and a Playwright CLI with Chromium installed. Set the first two values to match the installation. The control socket closes just this forward. The trap also stops the shadow if the screenshot command fails.

```sh
(
  set -eu
  host=runner-01
  stack=/srv/agent-studio/stack
  socket_dir=$(mktemp -d)
  start_output=$(ssh "$host" "sudo -n '$stack/shadow-studio.sh' start") || {
    rmdir "$socket_dir"
    exit 1
  }
  finish() {
    ssh -S "$socket_dir/control" -O exit "$host" 2>/dev/null || true
    ssh "$host" "sudo -n '$stack/shadow-studio.sh' stop"
    rmdir "$socket_dir"
  }
  trap finish EXIT
  trap 'exit 1' HUP INT TERM
  address=$(printf '%s\n' "$start_output" | awk '$1 == "address" {print $2}')
  test -n "$address"
  ssh -M -S "$socket_dir/control" -fNT -o ExitOnForwardFailure=yes \
    -L "127.0.0.1:18080:$address" "$host"
  ssh "$host" "sudo -n '$stack/shadow-studio.sh' status"
  playwright screenshot --browser chromium --viewport-size '1440,1000' \
    --wait-for-selector '[data-testid="studio-titlebar"]' \
    http://127.0.0.1:18080/ studio-owner.png
)
```

For interactive inspection, open `http://127.0.0.1:18080/` in a browser while the forward is open. For a before/after pair, run the session once per release, supplying the candidate tag after `start` on the second run and a different screenshot filename. Actions and screenshots can contain production data.

Start requires at least 15 percent of the scratch filesystem's capacity available. The defaults are **4 GiB** (`STUDIO_SHADOW_LIMIT_MIB=4096`) and **30 minutes** (`STUDIO_SHADOW_LIFETIME_SECONDS=1800`). Supply either setting via `sudo env` before the start command. Status reports measured bytes, byte limit, age and lifetime in seconds, container states, address and resource usage. For a web image without a health check, `web=running` confirms only that its process is running. The screenshot command waits for the Studio title bar to render. The API is limited to 12 GiB and four CPUs, the web server to 512 MiB and one CPU.

The startup loop checks the limits while waiting for health. If Docker fails to inspect the writable layers or the shadow address, the tool retries that inspection once after a second. A transient systemd service then checks every five seconds and tears down both containers, the network and overlays when either threshold is reached, a container exits, or measurement fails. The size includes allocated blocks in the three upper directories and Docker's two writable container layers. The check can overshoot between samples. Docker logs, image storage, anonymous volumes and host-wide free space are outside that measurement. Use `sudo ./shadow-studio.sh stop` to release the session early or retry a failed cleanup. The next start also reclaims stopped leftovers after a host restart.

## Prune preparation copies

Use the runner service's configured `RUNNER_WORKDIR` and the project's directory name. The sweep visits only immediate, lowercase 32-hex directory names in `$RUNNER_WORKDIR/PROJECT/caches/preparation/.runs`. It checks directory age (over 30 minutes) and reads host process environments for the preparation path and attempt ID. The suffix matches paths inside work containers too. A permission error aborts the sweep. Run as root with the full host PID namespace and procfs visible. `STUDIO_PROC_ROOT` selects an alternate mount of that same host procfs.

The sweep preserves recent, referenced and unrecognized entries, symbolic links and the published cache. The process scan is a snapshot. References held only in an open file or acquired after the scan are outside its evidence. This is a temporary operator remedy until runner-owned end-of-attempt cleanup is deployed.

To schedule it, adapt the three installation values in this example for `/etc/cron.d/studio-prune-prep`. The command writes one summary to stdout per successful sweep. Cron reports errors on stderr. Remove the cron entry when the runner takes ownership.

```cron
RUNNER_WORKDIR=/home/agent/runner-work
*/15 * * * * root /srv/agent-studio/stack/prune-prep-runs.sh PROJ-002 >> /var/log/studio-prune-prep.log
```
