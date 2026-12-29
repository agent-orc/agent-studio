# Studio outage watch and host service report

Version: 2026-12-28 (AGT-5350, AGT-5539)

On 22 December 2026 the power supply of runner-01 failed at 11:44Z and the
host stayed off until 12:15Z. The board, its alarms and its messages all run
on that host, so none of them could report the outage. After the restart
`agent-studio-website.service` had failed and both runner services had stopped
with exit code 4 because the API was not ready yet.

Two parts of the `agent-host` binary close that gap:

- `agent-host studio-watch` runs on a **second host** (KORI). It checks the
  public health route of Studio, opens an outage after five failed checks in a
  row, and sends one message when the outage opens and one when it closes.
  Once Studio answers again, it hands the outage record over to Studio. The
  operations page then shows its start, end and duration.
- `agent-host host-services-report` runs on the **Studio host**. After a
  boot, and every 15 minutes after that, it reports the state of the units
  and containers the host must run. When the previous API process ended
  without a clean shutdown, the operations page lists the ones that are not
  running.

Not covered: automatic restart of runner services (AGT-5333) and a second
Studio server that takes over.

## Outage rules

| Rule | Value |
|---|---|
| Check | `GET` on `STUDIO_WATCH_HEALTH_URL`, default `$RUNNER_SERVER_URL/healthz`. Any 2xx answer counts as healthy. Redirects are not followed. |
| Interval and timeout | 60 s and 10 s (`STUDIO_WATCH_INTERVAL_SECONDS`, `STUDIO_WATCH_TIMEOUT_SECONDS`) |
| Opening | 5 failed checks in a row (`STUDIO_WATCH_FAILURE_THRESHOLD`). The outage starts at the first failed check of that streak, so it is noticed within five minutes. A single failed check sends nothing. |
| Symptoms | `no-connection`, `timeout`, or `http-<status>`, collected over the whole outage. The last error text is kept as the detail. |
| Planned switch | No outage opens for 10 minutes after the last successful check if Studio announced a switch in it. See [Planned switch](#planned-switch). |
| Closing | The first successful check closes the outage. Its time is the end of the outage. |
| Messages | One `studio-outage-opened` and one `studio-outage-closed` message per outage, on every configured channel |
| Restart | The watcher writes its state to `STUDIO_WATCH_STATE_FILE` after every step. A restarted watcher keeps an open outage open and does not send the opening message again. |

### Planned switch

A [deploy](studio-deploy.md#messages-about-a-version) closes integration admission at least 90 seconds before
it replaces the server. From then on the health route answers with the header
`X-Agent-Studio-Planned-Switch: true`. When Studio then stops answering, the
watcher counts the failed checks as usual but opens no outage in the first 10
minutes after its last successful check. If Studio is still away after that,
the outage opens at once and starts at the first failed check. A successful
check without the header ends the pause.

So a switch of one minute sends no alarm, and one of 11 minutes does. An
outage that is not planned is reported after five failed checks as before. With
`STUDIO_WATCH_INTERVAL_SECONDS` above 90 the watcher can miss the header. The
watcher needs an `agent-host` release with this rule. An older one ignores the
header.

### Message channels

The channel is replaceable (`IStudioOutageChannel` in
`runner/StudioOutageWatch.cs`). Two channels are built:

- **File log**, always on. Each message is one JSON line in
  `STUDIO_WATCH_LOG_FILE`, with the fields `event`, `text`, `at` and `outage`.
- **Webhook**, on when `STUDIO_WATCH_WEBHOOK_URL` is set. The same JSON
  document is sent as a `POST`. The `text` field carries the readable message,
  which chat webhooks that read `text` display as is.

Without a webhook address the watcher writes only the log. It notes this once
at start and keeps running. A message that a channel did not take, such as a
webhook answering 5xx or a full disk, stays queued and is retried on the next
check. After a day it is dropped from the queue with a line in the journal.

#### Owner step: choose the chat

The Owner names one chat that accepts a webhook and gives its address to the
operator. Until then, leave both places below empty. Outages are then only in
the log and on the operations page, and messages about new versions appear only
in Studio.

The address goes to two hosts, because each of them reports what the other one
cannot:

1. On KORI, for outages: set `STUDIO_WATCH_WEBHOOK_URL` in
   `/etc/agent-runner/studio-watch.env` and restart `agent-studio-watch.service`.
2. On the Studio host, for [messages about new versions](studio-deploy.md#messages-about-a-version):
   write the address as the only line of a file that the account of the deploy
   service can read.

   ```sh
   sudo install -m 0640 -o root -g studio-deploy /dev/null /etc/agent-studio/studio-deploy-webhook
   sudoedit /etc/agent-studio/studio-deploy-webhook
   ```

   Then set `"messages": {"webhookFile": "/etc/agent-studio/studio-deploy-webhook"}`
   in `/etc/agent-studio/studio-deploy.json`. No restart is needed. The next
   message goes to the chat, and older ones are not sent again.

### Handover to Studio

When the outage closes, the record is queued for Studio. While Studio answers
its health route, the watcher posts the record to
`POST /api/v1/runners/{runnerId}/studio-outages`, using the runner credential
of the host (`RUNNER_SERVER_URL`, `RUNNER_ID`, and `RUNNER_AUTH_TOKEN_FILE` or
the host certificate from `runner.env`). Studio stores a record only after it
is on disk and answers `{"recorded": true}`. A repeated record with the same
`id` answers `{"recorded": false}` and is not stored twice. A 5xx or
connection error keeps the record queued for the next check. A 400 means the
record is malformed and will never be accepted, so it is dropped; the log
still has it.

The operations page reads the records at **Operations › Monitoring ›
Studio outages** (`GET /api/system/host-recovery`, Operator role). It shows
start, end, duration, symptoms and the watching host, newest first. Studio
keeps the last 200 records in `<TaskRepository>/.runtime/host-recovery/host-recovery.json`.

Set `STUDIO_WATCH_HANDOVER=false` on a host without runner credentials. The
watcher then only sends messages.

## Install the watcher on KORI

The watcher uses the `agent-host` release that is already installed for the
runner (`/opt/agent-host/current`). It needs no slot, claim or CLI.

```sh
sudo install -d -o agent-runner -g agent-runner -m 750 /var/lib/agent-runner/studio-watch
sudo install -m 640 -o root -g agent-runner deploy/systemd/agent-studio-watch.env.example /etc/agent-runner/studio-watch.env
sudoedit /etc/agent-runner/studio-watch.env   # set STUDIO_WATCH_HEALTH_URL
sudo install -m 644 deploy/systemd/agent-studio-watch.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now agent-studio-watch.service
journalctl -u agent-studio-watch -n 20
```

The first journal lines name the checked URL, the interval and the threshold.
They also say whether only the log is written. The health URL must answer 2xx
from KORI without a browser login. If the access layer guards the public
hostname, point the watcher at a route it can reach, for example the private
network address of the Studio edge.

When KORI runs its runner roles as k3s pods, run the watcher as a systemd unit
on the KORI node itself. The pods restart with the cluster and do not keep the
state file.

## Install the host service report on the Studio host

The report uses the runner credential of the Studio host. Its user must be
able to run `systemctl show` and `docker inspect`, so add `agent-runner` to
the `docker` group or use the user that already runs the website stack.

```sh
sudo install -m 640 -o root -g agent-runner deploy/systemd/agent-host-services-report.env.example /etc/agent-runner/host-services-report.env
sudoedit /etc/agent-runner/host-services-report.env   # units and container names of this host
sudo install -m 644 deploy/systemd/agent-host-services-report.service deploy/systemd/agent-host-services-report.timer /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now agent-host-services-report.timer
sudo systemctl start agent-host-services-report.service
journalctl -u agent-host-services-report -n 5
```

Take the container names from `docker ps -a --format '{{.Names}}'`. A unit
runs when its `ActiveState` is `active`. A container runs when its status is
`running` and its health check is not `unhealthy`. An unknown unit or a
missing container is reported as not running. After a boot, Studio may still
be starting when the timer fires 3 minutes later. The report collects again
and retries every 30 seconds for `HOST_SERVICES_RETRY_MINUTES` (default 30).

Studio decides whether the stop was unclean from the API's own boot markers
(`startup.json` and `last-shutdown.json` in the backend log directory). A power
loss or an OOM kill leaves no shutdown marker. In that case, the Monitoring
view shows **Unclean stop** and lists, per host, every reported unit and
container that is not running, with its state and exit code.

## Test

Automated tests:

- `StudioOutageWatchTests` (runner.Tests) runs against a fake Studio server,
  a fake webhook and a controlled clock. It checks that:
  - an outage opens after five failed checks, sends one message and closes
    with one message;
  - a single failed check sends nothing;
  - without an address the watcher only writes the log and does not fail;
  - the record is handed over after Studio is back, exactly once, even when
    the first attempt fails;
  - a restarted watcher does not repeat the opening message;
  - a failing webhook is retried.
- `HostServiceReportTests` (runner.Tests) covers the parsing of units and
  containers, and the retry while Studio starts.
- `HostRecoveryEndpointTests` (backend.Tests) checks that a record is stored
  once, survives a restart and shows its duration. It also checks the view
  after an unclean stop and the route permissions.

Manual test on KORI, without touching Studio. Run each command as
`agent-runner`, for example through `sudo -u agent-runner env ...`:

```sh
export STUDIO_WATCH_HEALTH_URL=http://127.0.0.1:9/healthz   # nothing listens here
export STUDIO_WATCH_STATE_FILE=/tmp/studio-watch-test/state.json
export STUDIO_WATCH_LOG_FILE=/tmp/studio-watch-test/outages.log
export STUDIO_WATCH_HANDOVER=false
for i in 1 2 3 4 5; do /opt/agent-host/current/agent-host studio-watch --once; done
cat /tmp/studio-watch-test/outages.log     # one studio-outage-opened line
STUDIO_WATCH_HEALTH_URL=https://studio.example.org/healthz /opt/agent-host/current/agent-host studio-watch --once
cat /tmp/studio-watch-test/outages.log     # plus one studio-outage-closed line
rm -r /tmp/studio-watch-test
```

`--once` runs a single check against the persisted state. To test a webhook
before it goes live, export `STUDIO_WATCH_WEBHOOK_URL` for the same loop. To
test the handover, leave `STUDIO_WATCH_HANDOVER` unset with `runner.env`
loaded. The record then appears under Operations › Monitoring.
