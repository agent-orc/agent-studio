# Run-target hosting alongside Studio and a coding runner

Use this guide on runner-01 after Studio and `agent-host` have been updated to the same release. The example hosts apps at `*.omgai.dev` using Cloudflare and Studio's existing public Caddy. Substitute the actual Studio URL, project ID and installed stack directory in the commands. The public run-target edge with on-demand TLS is a separate planned card and is outside this setup.

## 1. Operator: install the service account and product files

On runner-01, use the extracted, verified agent-host release (the directory containing `deploy/agent-host`) and the installed `/opt/agent-host/current/agent-host`. Run the following as the privileged operator. Docker Engine 28 or later and the Compose plugin must already work (older Docker releases could expose localhost-published ports on the same L2 network).

```bash
sudo useradd --system --user-group --home-dir /var/lib/agent-run-target --shell /usr/sbin/nologin agent-run
sudo usermod -aG docker agent-run
id agent-run
id agent
sudo install -d -o agent-run -g agent-run -m 0700 /var/lib/agent-run-target /var/lib/agent-run-target/work /var/lib/agent-run-target/state /var/lib/agent-run-target/backups
sudo install -d -o root -g agent-run -m 0750 /etc/agent-run-target
sudo install -d -o agent-run -g agent-run -m 0700 /etc/agent-run-target/enrollment /etc/agent-run-target/secrets
sudo install -o root -g agent-run -m 0640 deploy/agent-host/run-target.env.example /etc/agent-run-target/run-target.env
sudo install -o root -g root -m 0644 deploy/agent-host/systemd/agent-run-target.service /etc/systemd/system/agent-run-target.service
sudo install -o root -g root -m 0644 deploy/agent-host/systemd/agent-run-target-proxy.socket /etc/systemd/system/agent-run-target-proxy.socket
sudo install -o root -g root -m 0644 deploy/agent-host/systemd/agent-run-target-proxy.service /etc/systemd/system/agent-run-target-proxy.service
sudo systemctl daemon-reload
sudo -u agent-run docker version
```

On repeat installation, skip `useradd` if `id agent-run` succeeds. Confirm `agent` is outside the docker group. The service uses its own home, `/var/lib/agent-run-target`, and hides `/home` from the process. The installed `/etc/agent-run-target/run-target.env` contains these values.

```dotenv
RUNNER_ROLE=run-target
RUNNER_ENROLLMENT_CONFIG_DIR=/etc/agent-run-target/enrollment
RUNNER_AUTH_TOKEN_FILE=/etc/agent-run-target/enrollment/runner.token
RUNNER_STATE_DIR=/var/lib/agent-run-target
RUNNER_WORKDIR=/var/lib/agent-run-target/work
RUN_TARGET_STATE_DIR=/var/lib/agent-run-target/state
RUN_TARGET_BACKUP_DIR=/var/lib/agent-run-target/backups
RUN_TARGET_SECRET_DIR=/etc/agent-run-target/secrets
RUN_TARGET_SECRET_RUNTIME_DIR=/run/agent-host/run-target-secrets
RUN_TARGET_EDGE_BIND=127.0.0.1
RUN_TARGET_EDGE_TLS_MODE=upstream
RUN_TARGET_HTTP_PORT=18080
Preview__BaseDomain=omgai.dev
```

`RuntimeDirectory=agent-host` creates `/run/agent-host` on tmpfs with mode 0700 and preserves it over service restarts. A reboot clears it. The daemon reconstructs runtime secrets. Back up `/var/lib/agent-run-target/backups` off-host as part of the installation backup schedule. For repository-backed previews, the operator provisions Git read access to reviewed delivery refs under `agent-run`'s home, using a role-specific read-only deploy key or credential helper. Install Git, and optionally the Playwright CLI and Chromium for screenshots under this same home. Use `RUN_TARGET_PREVIEW_BUILD_IMAGE` for a digest-pinned toolchain if the default Node 22 image is unsuitable.

## 2. Operator and Owner: enroll the run host within 15 minutes

Operator, start the request as `agent-run`. Use the installation HTTPS URL accessible to host enrollment clients and the exact project ID. Repeat `--project` for each additional permitted project.

```bash
studio_url=https://studio.omgai.dev
project_id=benchmark
sudo -u agent-run env HOME=/var/lib/agent-run-target RUNNER_ENROLLMENT_CONFIG_DIR=/etc/agent-run-target/enrollment /opt/agent-host/current/agent-host --request-enrollment "$studio_url" --name runner-01-run-target --purpose deploy --project "$project_id"
```

Owner, open Studio **Needs you > Host enrollment**, compare the displayed code with the operator, check the `deploy` purpose and project list, and approve within 15 minutes. The command consumes the approval and writes `/etc/agent-run-target/enrollment/runner.token` and `/etc/agent-run-target/enrollment/installation.env` with mode 0600. The latter contains `RUNNER_SERVER_URL`, the server-issued `RUNNER_ID`, `RUNNER_NAME` and `RUNNER_AUTH_TOKEN_FILE`. Keep the coding host's enrollment separate. If the request expires or is rejected, run the request again with the correct details.

## 3. Operator: start the run target and configure the project

```bash
sudo systemctl enable --now agent-run-target.service
sudo systemctl status agent-run-target.service --no-pager
sudo journalctl -u agent-run-target.service -n 40 --no-pager
sudo sed -n 's/^RUNNER_ID=//p' /etc/agent-run-target/enrollment/installation.env
```

Use the printed ID when assigning the project's container environment to this host. Sign in as the operator with existing project Admin access (`project.settings.write`). Set the project's allowed domain suffix through `PUT /api/projects/benchmark/run-target-domain-suffixes` with JSON `{"suffixes":["omgai.dev"]}`. Open the browser developer console on the Studio origin and run the following, substituting the project ID from step 2. This uses the existing Admin session and CSRF cookie.

```javascript
const projectId = 'benchmark';
const csrf = document.cookie.split('; ').find(cookie => cookie.startsWith('__Host-agentstudio-csrf=')).split('=')[1];
const response = await fetch(`/api/projects/${encodeURIComponent(projectId)}/run-target-domain-suffixes`, {
  method: 'PUT',
  headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': decodeURIComponent(csrf) },
  body: JSON.stringify({ suffixes: ['omgai.dev'] }),
});
console.log(response.status, await response.json());
```

Expect `{"suffixes":["omgai.dev"]}`. Assign individual environments concrete names such as `bench-v1.omgai.dev`, `bench-v2.omgai.dev` and `bench.omgai.dev` with destination `edge`, the enrolled `targetHostId`, `edge` mode `cloudflare`, the image digest, its listening port and health path. Wildcard environment domains are invalid. For the test environment, add `docs/deployments/environments/bench-v1.json` in the test project repository with the server-issued ID substituted below, and deliver it through the project's existing reviewed release flow.

```json
{
  "id": "bench-v1",
  "name": "Benchmark version 1",
  "kind": "stage",
  "targetHostId": "<server-issued RUNNER_ID>",
  "address": "https://bench-v1.omgai.dev",
  "template": "container",
  "destination": "edge",
  "containerPort": 8080,
  "healthUrl": "https://bench-v1.omgai.dev/",
  "healthPath": "/",
  "domains": ["bench-v1.omgai.dev"],
  "edge": "cloudflare",
  "secretRefs": []
}
```

For previews add `Preview__BaseDomain=omgai.dev` and `Preview__HostId=<server-issued RUNNER_ID>` to the installed Studio stack `.env`, then run `sudo docker compose up -d --no-deps --pull never api` from that directory. Use the same `Preview__BaseDomain` in the run-target service. The previews host must have deploy scope and project access and be designated non-Production.

## 4. Owner: provision Cloudflare DNS and origin TLS

In the `omgai.dev` zone, create a proxied wildcard `A` record named `*` pointing to runner-01's public IPv4 address. Retain the explicit Studio DNS record. Set SSL/TLS encryption mode to **Full (strict)**. Enable the existing account-specific zone-level Authenticated Origin Pulls configuration for the wildcard. Generate a Cloudflare Origin CA certificate and private key covering `*.omgai.dev` and securely transfer them to the operator as `apps-origin.pem` and `apps-origin.key`. The account-specific origin-pull CA already installed for Studio is reused.

## 5. Operator: enable Studio's apps edge

Change into the installed Studio stack directory containing `.env`, `compose.yaml` and the matching release Caddyfiles. Read the actual data directory from `.env` and install the transferred certificate and key. The public Caddy container runs as UID 10001 and mounts the origin-pull directory read-only.

```bash
data_dir=$(sed -n 's/^STUDIO_DATA_DIR=//p' .env)
sudo install -o 10001 -g 10001 -m 0644 apps-origin.pem "$data_dir/origin-pull/apps-origin.pem"
sudo install -o 10001 -g 10001 -m 0600 apps-origin.key "$data_dir/origin-pull/apps-origin.key"
sudo systemctl enable --now agent-run-target-proxy.socket
sudo systemctl status agent-run-target-proxy.socket --no-pager
```

Set these entries in the installed `.env` (replace any existing entries). The Studio container reaches the loopback HTTP listener via the systemd socket proxy at `/run/studio-apps/edge.sock`. The socket is owned by UID 10001 with mode 0600, and the directory is mounted read-only into Caddy. The proxy opens a connection to `127.0.0.1:18080` on the host. The inner edge listens on HTTP port 80 in its container and routes by the original Host header. Its HTTPS and QUIC ports are not published in upstream mode.

```dotenv
STUDIO_CADDYFILE=./Caddyfile.cloudflare
STUDIO_PUBLIC_CLOUDFLARE_EDGE=true
STUDIO_RESTART_POLICY=on-failure
STUDIO_CLOUDFLARE_ALLOW_DIRECT=false
STUDIO_APPS_ENABLED=true
STUDIO_APPS_DOMAIN=omgai.dev
STUDIO_APPS_UPSTREAM=unix//run/studio-apps/edge.sock
STUDIO_APPS_SOCKET_DIR=/run/studio-apps
```

Validate the edge configuration against the matching extracted Studio release stack and recreate only the edge container.

```bash
release_stack=/path/to/extracted/matching/studio/stack
bash check-edge-config.sh "$release_stack"
sudo docker compose config --quiet
sudo docker compose run --rm --no-deps edge caddy validate --config /etc/caddy/Caddyfile --adapter caddyfile
sudo docker compose up -d --no-deps --pull never edge
sudo docker compose logs --tail 40 edge
```

## Security

The work host and run host share one machine in this placement. Their system users, state directories, credentials and enrollment principals are independent. Only the run-target service account `agent-run` receives Docker group access. Docker access is root-equivalent, so the coding account `agent` must stay outside the group. The run service cannot directly read `/home/agent` under its systemd profile. The application containers run on isolated app networks with no host network, no published app ports and no Docker socket. Only the run-target edge publishes a port, bound to IPv4 loopback. Studio Caddy accepts app requests only from Cloudflare IPs with valid account-specific origin-pull mTLS. The inner edge trusts incoming forwarded headers only from loopback. Docker bridge translation can cause the inner edge to see a gateway peer, in which case those headers are ignored. The inner proxy sets the upstream scheme to HTTPS from the host configuration. Studio session and CSRF cookies are host-only `__Host-` cookies, and the apps proxy removes Studio cookie names even if a client supplies them directly. Keep app domains out of Studio's CORS and CSP origins.

The kernel, Docker daemon, disk, CPU, memory, physical network and host administrator remain shared. Host-level compromise or resource exhaustion can affect both roles. The k3s platform will replace this placement under the planned card **Move hosted apps to the k3s platform** after AGT-5144.

## Checks (operator)

Deploy a test HTTP app in the selected project at `bench-v1.omgai.dev` with container port `8080`, health path `/` and no secrets. For example, a test project can use this `Dockerfile` and publish its result as a digest-pinned artifact through the normal project release flow. The `/headers` endpoint is only for the test environment.

```dockerfile
FROM node:22.23.1-bookworm-slim@sha256:6c74791e557ce11fc957704f6d4fe134a7bc8d6f5ca4403205b2966bd488f6b3
CMD ["node", "-e", "require('node:http').createServer((req,res)=>{res.setHeader('content-type','text/plain');res.end(req.url==='/headers'?JSON.stringify(req.headers):'run-target-ok')}).listen(8080,'0.0.0.0')"]
```

Verify the service and its loopback port and then the public hostname.

```bash
sudo systemctl is-active agent-run-target.service agent-run-target-proxy.socket
sudo docker port rt-edge
curl --fail --header 'Host: bench-v1.omgai.dev' http://127.0.0.1:18080/
curl --fail https://bench-v1.omgai.dev/
```

Expect `127.0.0.1:18080` for the HTTP port, no HTTPS port, and the same known app response from both requests. Confirm Studio still answers at its existing HTTPS hostname. Confirm the test app's `/headers` response contains `app-check=visible` and neither `studio-session-probe` nor `studio-csrf-probe` when sending synthetic cookie values.

```bash
curl --fail --header 'Cookie: __Host-agentstudio-session=studio-session-probe; __Host-agentstudio-csrf=studio-csrf-probe; app-check=visible' https://bench-v1.omgai.dev/headers
```

In a browser signed into Studio, navigate to the test app and inspect the request cookies in developer tools. Neither `__Host-agentstudio-session` nor `__Host-agentstudio-csrf` may be sent to the app hostname.
