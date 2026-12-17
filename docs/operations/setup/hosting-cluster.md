# Hosting cluster installation

S10 implements the owner decisions of 16 December 2026. Rehearse on disposable
VMs. The operator installs on runner-01 after the owner's approval. Token
Economy (TE-119) moves first, followed by the six sites. Family (FAM-3) and
MemoWikis use the approval and verified-backup rules for applications with user
data. The MemoWikis rebuild and the production Web-VM join have their own cards.

## Deployment coordinates

| Setting | Value |
|---|---|
| Environment repository | The private environment repository already used for Studio's `clusters/dev/` and `clusters/prod/`. Use its operator-supplied SSH URL and protected `main` branch. |
| Flux root | `clusters/hosting/`, seeded from [the hosting template](../../../deploy/k8s/hosting/environment-repository/clusters/hosting/). |
| Application paths | `clusters/hosting/apps/token-economy/`, `clusters/hosting/apps/family/`, and `clusters/hosting/apps/sites/`. Add the application resource references to the root through a Platform change. |
| Application image registry | GitHub Container Registry, `ghcr.io/agent-orc/<application>@sha256:<digest>`. Each project publishes its package and grants the hosting pull identity read access. |
| Application namespaces | `hosting-token-economy`, `hosting-family`, and `hosting-sites`. |
| Storage | k3s `local-path` and per-application backups. Local volumes stay on their original nodes. An etcd snapshot covers Kubernetes state and cannot recover application volume data. |

The Release manager uses the deploy instructions in each application's
repository. Studio's executor changes the release digest and Flux applies it.
Protect the platform root and wiring so that only a Platform change through the
environment repository can modify them. Scope each application executor to its
approved release-digest path. Team members receive no shell or cluster-admin
credentials. For K1, an approved green check triggers reconciliation unless
the owner holds it. Verify the hostname and revert the digest on failure. K2
requires owner approval, the same commit tested on Stage, and a verified backup
before production. Only the owner can authorize restoration of user data.
Studio's K3 rules remain in the [Studio setup](./k3s-install.md).

## 1. Prepare and preview

From the checkout on the target, set the node's private IPv4 address and
interface. Use a private routed link between all three hosts. Permit TCP 6443,
2379–2380, and 10250 and UDP 8472 between the hosting nodes and deny public
access to those ports. Review existing routes and Docker networks against
the pod CIDR `10.76.0.0/16` and service CIDR `10.77.0.0/16`. Leave the
existing Docker bridge and Caddy port bindings in place.

```bash
ip -4 route
ip -br -4 address
sudo docker network ls
sudo ss -lntup
deploy/k8s/hosting/install --dry-run --node-ip "$NODE_IP" --peer-interface "$PEER_IFACE"
```

Expect the private interface and IP in the inventory, no conflicting routes,
and the existing edge on ports 80 and 443. The preview prints the proposed
k3s YAML, CPU cap and follow-up steps, ending with `Files changed: 0. Services
changed: 0.` The preview does not require root, dependencies or credentials.

The target needs systemd, cgroup v2, at least four logical CPUs, and `curl`,
`flock`, `ip`, `rclone`, and `unzip`. Install missing prerequisites through the
host's package manager. k3s reserves 1.5 CPUs and 1 GiB for host services,
including the agents and Docker, and 0.5 CPU and 512 MiB for Kubernetes.
The systemd `kubepods.slice` hard caps all pods together at two CPUs per node,
including when they burst above their requests. The k3s service itself runs
outside that slice. Flux installs individual CPU, memory, pod and storage quotas
for the three application namespaces. A six-site rollout can fit one small
pod per site plus rollout headroom in the sites namespace.

## 2. Configure off-host backup and install the first server

The operator creates a root-owned 0600 rclone configuration at
`/etc/rancher/k3s/hosting-rclone.conf`. Use the owner's authorized Google Drive
and OneDrive accounts. Set up their provider remotes with private folders,
then define encrypted rclone remotes called `gdrive` and `onedrive` rooted at
those folders. Store the recovery credentials and encryption passwords in
operator custody outside the cluster.

```bash
sudo install -d -m 0755 /etc/rancher/k3s
sudo install -m 0600 /dev/null /etc/rancher/k3s/hosting-rclone.conf  # First setup only
sudo rclone --config /etc/rancher/k3s/hosting-rclone.conf config
sudo rclone --config /etc/rancher/k3s/hosting-rclone.conf listremotes
sudo deploy/k8s/hosting/install --apply --node-ip "$NODE_IP" --peer-interface "$PEER_IFACE"
sudo k3s kubectl wait --for=create "node/$(hostname)" --timeout=300s
sudo k3s kubectl wait --for=condition=Ready "node/$(hostname)" --timeout=300s
sudo k3s kubectl get nodes
sudo systemctl show -p CPUQuotaPerSecUSec --value kubepods.slice
sudo cat /sys/fs/cgroup/kubepods.slice/cpu.max
sudo systemctl list-timers hosting-etcd-backup.timer
```

The first two commands create the directory and blank config without output.
The config wizard sets up the provider remotes and encrypted aliases.
`listremotes` lists `gdrive:` and `onedrive:` alongside the provider remotes.
Apply prints `2s`, runs the pinned k3s installer and reports that k3s and the
timer are installed. The waits report that the node was created and became
ready. The node settles at `Ready` with `control-plane,etcd,master`
or the corresponding control-plane and etcd role labels. The CPU quota reads
`2s`, and the first value in `cpu.max` is twice the second value (typically
`200000 100000`). The timer lists `hosting-etcd-backup.service` in the
`ACTIVATES` column.
Keep the same options for a retry. The installer refuses a differing existing
k3s config, so investigate that difference before retrying.

## 3. Bootstrap Flux

Set `HOSTING_ENV_CHECKOUT` to an operator checkout of the private environment
repository. Set `HOSTING_ENV_REPO` to its SSH URL. Copy the seed once and
publish it to `main` through the usual repository review.

```bash
install -d "$HOSTING_ENV_CHECKOUT/clusters/hosting"
cp -R deploy/k8s/hosting/environment-repository/clusters/hosting/. \
  "$HOSTING_ENV_CHECKOUT/clusters/hosting/"
git -C "$HOSTING_ENV_CHECKOUT" status --short -- clusters/hosting
```

The first two commands are silent. Git shows the new hosting directory. Its
root references `flux-system/`, which the bootstrap command creates.

Run Flux CLI v2.10.2 with the hosting admin kubeconfig. Use a temporary
operator key authorized to write the bootstrap files on `main`. Give the
long-lived key read-only access to the environment repository.

```bash
sudo flux bootstrap git --version=v2.10.2 --url="$HOSTING_ENV_REPO" \
  --branch=main --path=clusters/hosting --components=source-controller,kustomize-controller \
  --private-key-file="$BOOTSTRAP_KEY" --silent --kubeconfig=/etc/rancher/k3s/k3s.yaml
sudo flux create secret git flux-system --url="$HOSTING_ENV_REPO" \
  --private-key-file="$HOSTING_READ_KEY" --export |
  sudo k3s kubectl apply --server-side -f -
sudo flux reconcile kustomization flux-system --with-source \
  --kubeconfig=/etc/rancher/k3s/k3s.yaml
sudo k3s kubectl get ns hosting-sites hosting-token-economy hosting-family
sudo k3s kubectl -n kube-system get service hosting-ingress
```

Bootstrap reports the repository revision and healthy controllers. Secret
replacement reports `secret/flux-system serverside-applied`. If field ownership
conflicts, repeat that same apply with `--force-conflicts` for this single
secret. Revoke the bootstrap key after the reconcile reports an applied
revision. Expect three active namespaces and a `ClusterIP` service at
`10.77.0.80` on port 80. For a private application image, provision a
`hosting-registry-pull` secret in each relevant namespace from a read-only
GHCR Docker config. Application manifests reference it in
`spec.template.spec.imagePullSecrets`.

```bash
sudo k3s kubectl -n "$APP_NAMESPACE" create secret generic hosting-registry-pull \
  --type=kubernetes.io/dockerconfigjson --from-file=.dockerconfigjson="$GHCR_DOCKER_CONFIG"
```

Expect `secret/hosting-registry-pull created`. Keep that file and the Secret
data out of Git.

## 4. Ingress and certificates

Use k3s's packaged Traefik to route standard Kubernetes Ingress resources by
host. Keep ServiceLB disabled. The hosting Service selects Traefik pods via
a cluster-internal VIP, so it needs no node ports or host bindings. Caddy
already owns the public edge and handles ACME issuance and renewal there.
This keeps certificates and public listeners in the existing Caddy stack.
Create each application Ingress with `ingressClassName: traefik` and its exact
host. Configure the application with its public HTTPS origin.

Publish DNS for the hosted name to the runner-01 edge. For Caddy's public
ACME path, allow the challenge to reach the edge and use a DNS-only record
during issuance. Leave the existing Studio host and its access rules in the
active Caddyfile. Work in the existing Studio Compose stack directory where
`STUDIO_CADDYFILE` selects the mounted file. Prepare `CANDIDATE_CADDYFILE`
from that active file plus the app block in the
[edge example](../../../deploy/k8s/hosting/edge/hosted.caddy.example), using
the approved DNS name. Set `EDGE_CADDYFILE` to the active host-side file.

```bash
docker compose exec -T edge sh -c 'cat > /tmp/hosting.Caddyfile' < "$CANDIDATE_CADDYFILE"
docker compose exec -T edge caddy validate --config /tmp/hosting.Caddyfile --adapter caddyfile
cp "$EDGE_CADDYFILE" "$EDGE_CADDYFILE.before-hosting"
cat "$CANDIDATE_CADDYFILE" > "$EDGE_CADDYFILE"
docker compose exec -T edge caddy reload --config /etc/caddy/Caddyfile --adapter caddyfile
curl --fail --show-error --silent "https://$APP_HOST/"
```

File staging and the two host-side copies are silent. Validation prints
`Valid configuration`. Reload exits zero, keeping the existing listeners.
The final command returns the app response with a trusted certificate. Check
the existing Studio HTTPS health endpoint as well. If the hosted route
fails, restore the previous file and reload it.

```bash
cat "$EDGE_CADDYFILE.before-hosting" > "$EDGE_CADDYFILE"
docker compose exec -T edge caddy reload --config /etc/caddy/Caddyfile --adapter caddyfile
```

Restore is silent and reload exits zero. Review Caddy logs and the Traefik
Service endpoints before retrying. Persist the approved edge change through
the operator's deployed stack configuration so that a later stack deploy
picks it up.

## 5. Prove the snapshot path

Each server schedules compressed etcd snapshots every six hours at minute
zero and retains 14 scheduled snapshots locally. The persistent timer
copies completed, validated archives every hour with up to five minutes of
jitter. Transfers are immutable, with a byte-level read-back check at each
destination. The timer never deletes cloud copies. Review failed systemd
runs and cloud retention with the backup operator.

```bash
sudo k3s etcd-snapshot save --name hosting-manual
sudo k3s etcd-snapshot ls
sudo systemctl start hosting-etcd-backup.service
sudo journalctl -u hosting-etcd-backup.service -n 25 --no-pager
```

Save reports the archive name `hosting-manual-<node>-<timestamp>.zip`.
The listing includes that name. The service exits zero and the journal
contains `Verified hosting snapshots at gdrive:hosting/etcd` and
`Verified hosting snapshots at onedrive:hosting/etcd`.

Preserve the server token used to create each generation of snapshots.
It is required to decrypt bootstrap data during a restore. Store it
separately from the snapshots in each encrypted remote. Replace
`TOKEN_GENERATION` with a unique, recorded identifier for the token.

```bash
(
set -euo pipefail
for remote in gdrive onedrive; do
  target="$remote:hosting/recovery/$TOKEN_GENERATION/server-token"
  sudo rclone --config /etc/rancher/k3s/hosting-rclone.conf copyto --immutable \
    /var/lib/rancher/k3s/server/token "$target"
  sudo rclone --config /etc/rancher/k3s/hosting-rclone.conf cat "$target" |
    sudo cmp - /var/lib/rancher/k3s/server/token
done
)
```

Both commands are silent on success. A changed token requires a fresh
identifier. For restore, follow the [k3s embedded etcd recovery procedure](https://docs.k3s.io/datastore/backup-restore)
with a verified archive and its corresponding token. Restore application
volumes separately through their project procedures.

## 6. Join the other servers

The first server runs embedded etcd with one vote. Join the rebuilt
MemoWikis server once the Web-VM is ready to join immediately after it.
Two voters need both members for quorum. Three voters tolerate one
member loss. Caddy still runs on runner-01, so etcd quorum does not
provide edge failover. Use a unique hostname, the pinned k3s version,
the same private-network firewall rules and the backup prerequisites on
each joining host. Install the first server's token securely as
`/etc/rancher/k3s/hosting-server-token` (root-owned 0600), using the
operator's secret delivery channel. Set `FIRST_NODE_IP` to runner-01's
private address and set `NODE_IP` and `PEER_IFACE` on each joining host.

On MemoWikis run the preview, then apply.

```bash
deploy/k8s/hosting/install --dry-run --role server \
  --node-ip "$NODE_IP" --peer-interface "$PEER_IFACE" \
  --server "https://$FIRST_NODE_IP:6443" --token-file /etc/rancher/k3s/hosting-server-token
sudo deploy/k8s/hosting/install --apply --role server \
  --node-ip "$NODE_IP" --peer-interface "$PEER_IFACE" \
  --server "https://$FIRST_NODE_IP:6443" --token-file /etc/rancher/k3s/hosting-server-token
```

Expect a join plan with the server and token file path, then the
installation message. From runner-01, wait for the second member to be
Ready and promoted to an etcd voter before proceeding.

On runner-01, install the upstream etcdctl 3.7.1 client, matching the etcd
version embedded in the pinned k3s release. The native gRPC client works
with the k3s etcd endpoint and its existing client TLS credentials.

```bash
(
set -euo pipefail
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
cd "$scratch"
archive=etcd-v3.7.1-linux-amd64.tar.gz
curl -fsSLO "https://github.com/etcd-io/etcd/releases/download/v3.7.1/$archive"
printf '%s  %s\n' e8cd3fa8064c98137c5dbd78b76f969417ace84efb83c481041d7a52ffdd8fb9 "$archive" | sha256sum -c -
tar -xzf "$archive" etcd-v3.7.1-linux-amd64/etcdctl
sudo install -m 0755 etcd-v3.7.1-linux-amd64/etcdctl /usr/local/bin/etcdctl
)
/usr/local/bin/etcdctl version
```

Expect the archive checksum to report `OK` and the client version to report
`3.7.1`. Before adding the Web-VM, check both node readiness and etcd membership.

```bash
sudo k3s kubectl get nodes -o wide
ETCD_TLS=/var/lib/rancher/k3s/server/tls/etcd
sudo /usr/local/bin/etcdctl --endpoints=https://127.0.0.1:2379 \
  --cacert="$ETCD_TLS/server-ca.crt" --cert="$ETCD_TLS/client.crt" \
  --key="$ETCD_TLS/client.key" --dial-timeout=5s --command-timeout=15s \
  member list --write-out=table
```

Expect two Ready nodes with the etcd role and two named rows in the member
table, each with `STATUS` equal to `started` and `IS LEARNER` equal to `false`.
Proceed only when both checks succeed. A failed membership query or a learner
row means the voter gate has not passed.

On the Web-VM, use the vote role so the node registers with a
`NoSchedule` taint.

```bash
deploy/k8s/hosting/install --dry-run --role vote \
  --node-ip "$NODE_IP" --peer-interface "$PEER_IFACE" \
  --server "https://$FIRST_NODE_IP:6443" --token-file /etc/rancher/k3s/hosting-server-token
sudo deploy/k8s/hosting/install --apply --role vote \
  --node-ip "$NODE_IP" --peer-interface "$PEER_IFACE" \
  --server "https://$FIRST_NODE_IP:6443" --token-file /etc/rancher/k3s/hosting-server-token
```

Expect the same output with the Web-VM taint in the preview. From runner-01,
repeat the readiness and membership checks above, expecting three Ready nodes
and three started, named voters with `IS LEARNER` equal to `false`. Then check
the taint and application placement, setting `VOTE_NODE` to the Web-VM node name.

```bash
sudo k3s kubectl get node "$VOTE_NODE" -o jsonpath='{.spec.taints}{"\n"}'
sudo k3s kubectl -n hosting-sites get pods -o wide
sudo k3s kubectl -n hosting-token-economy get pods -o wide
sudo k3s kubectl -n hosting-family get pods -o wide
```

The Web-VM has `hosting.studio.io/vote-only=true:NoSchedule` and no
application pods. Keep application manifests free of tolerations for that
taint and leave pod placement to the scheduler. If a node fails to become
a voter, leave the current members running and inspect
`sudo journalctl -u k3s --no-pager -n 100`, which reports the join and raft
errors. Correct the peer connectivity or token before proceeding.

## Disposable VM rehearsal

Use three disposable VMs on a private subnet. Install Docker before k3s
on the first VM and use a Caddy container on the Docker bridge with ports
80 and 443 published. Give the fixture Git repository the production
`clusters/hosting/` layout. Use separate disposable backup destinations
for the two rclone remotes if owner cloud credentials are unavailable.
After successful Flux bootstrap, publish
[the sample](../../../deploy/k8s/hosting/lab/sample/) as
`clusters/hosting/sample/` and add it as a resource in the root. Start a
five-minute clock when the fixture commit is pushed. Configure Caddy with
the following block in the lab.

```caddyfile
sample.hosting.test {
    tls internal
    reverse_proxy 10.77.0.80:80
}
```

Set `LAB_ENV_CHECKOUT` to the disposable Git checkout after bootstrap and
`LAB_EDGE_CONTAINER` to the Caddy container name. Run the following on the
lab VM. Each command that changes Git operates on the disposable repository.

```bash
sudo docker cp "$LAB_EDGE_CONTAINER:/data/caddy/pki/authorities/local/root.crt" caddy-root.crt
git -C "$LAB_ENV_CHECKOUT" pull --ff-only
cp -R deploy/k8s/hosting/lab/sample "$LAB_ENV_CHECKOUT/clusters/hosting/"
printf '  - sample\n' >> "$LAB_ENV_CHECKOUT/clusters/hosting/kustomization.yaml"
git -C "$LAB_ENV_CHECKOUT" add clusters/hosting
git -C "$LAB_ENV_CHECKOUT" commit -m 'Add sample site'
started=$(date +%s)
git -C "$LAB_ENV_CHECKOUT" push
revision=$(git -C "$LAB_ENV_CHECKOUT" rev-parse HEAD)
sudo k3s kubectl -n hosting-sites wait --for=create deployment/sample-nginx --timeout=300s
sudo k3s kubectl -n hosting-sites rollout status deployment/sample-nginx --timeout=300s
sudo k3s kubectl -n flux-system get kustomization flux-system -o jsonpath='{.status.lastAppliedRevision}{"\n"}'
curl --fail --cacert caddy-root.crt --resolve "sample.hosting.test:443:$LAB_EDGE_IP" https://sample.hosting.test/
elapsed=$(($(date +%s) - started))
printf 'Expected revision %s, elapsed %ss\n' "$revision" "$elapsed"
test "$elapsed" -le 300
```

Docker copies the test CA to the client. Git prints the fixture commit and
push. Wait reports that the deployment was created and rollout completed.
Flux reports the same revision as `$revision`. Curl returns the nginx
welcome page with certificate validation enabled. The last test exits zero
when the entire reconciliation and HTTPS request takes at most five minutes.
Record the output from the snapshot and join checks in sections 5 and 6
before destroying the VMs. The fixture stays outside the production Flux root.
