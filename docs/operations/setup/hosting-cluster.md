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
`10.77.0.80` on port 80 for traffic inside the cluster. The Traefik pod stays
`Pending` until section 4 labels the entrance node. For a private application image, provision a
`hosting-registry-pull` secret in each relevant namespace from a read-only
GHCR Docker config. Application manifests reference it in
`spec.template.spec.imagePullSecrets`.

```bash
sudo k3s kubectl -n "$APP_NAMESPACE" create secret generic hosting-registry-pull \
  --type=kubernetes.io/dockerconfigjson --from-file=.dockerconfigjson="$GHCR_DOCKER_CONFIG"
```

Expect `secret/hosting-registry-pull created`. Keep that file and the Secret
data out of Git.

## 4. Public entrance

All hosted apps share one public entrance: the packaged Traefik of k3s. One
labelled node opens port 443 for it. A wildcard DNS record at Cloudflare points
to that node, and one certificate covers every name below the domain. Each app
brings its own name as a file next to its other manifests. The Studio keeps its
own DNS record and its Caddy. Hosted apps do not use either of them.

One node carries the entrance, so the loss of that node takes all hosted apps
offline. The second entrance is planned in AGT-5387.

Run the commands of this section on the entrance node, from the checkout. The
node needs `nft`, `openssl` and `curl`. Set these values first. The examples use
`example.test`.

```bash
ENTRANCE_NODE=$(hostname)            # Node name in the cluster
ENTRANCE_IP=192.0.2.10               # Public IPv4 address of this node
PUBLIC_IFACE=eth0                    # Interface that carries this address
OTHER_NODES="192.0.2.11, 192.0.2.12" # Other nodes; with one node, its own address
APP_DOMAIN=example.test              # Domain of the hosted apps
```

### Label the node

Choose a node whose port 443 is free. While the Caddy of the Studio runs on
runner-01, that node is not free: Kubernetes would take the port away from the
Studio. Join another server first (section 6) and use it here. The Web-VM with
the vote role cannot carry the entrance.

```bash
sudo ss -lntH 'sport = :443'
sudo k3s kubectl label node "$ENTRANCE_NODE" hosting.studio.io/ingress=true
sudo k3s kubectl -n kube-system rollout status deployment/traefik --timeout=300s
```

The first command prints nothing. If Docker runs on the node, also check that
`sudo docker ps --filter publish=443` lists no container. The label command
reports `labeled`, and the rollout ends with `successfully rolled out`. Without
a labelled node the Traefik pod stays `Pending`. An installation with older
platform files needs the label before it receives the new files, or its apps go
offline until the label is set.

A rollout stops the old pod before it starts the new one, because two pods
cannot hold the same port. Expect a short interruption with every change of the
Traefik values.

### Load the firewall

Kubernetes forwards a host port or a node port to a pod. Such a connection
never passes the `input` chain, so a firewall that allows only SSH there does
not stop it. The [firewall example](../../../deploy/k8s/hosting/firewall/hosting.nft.example)
therefore also has a `forward` chain. New connections from the public interface
reach a pod only if they come from Cloudflare and asked for port 443. To the
node itself, the public interface admits SSH, ICMP and the cluster ports of the
other nodes. Change `ssh_port` in the file if SSH uses another port.

Load the file only on the entrance node. On runner-01 it would close the public
ports that Docker publishes there. The timer removes the rules after two
minutes, so a mistake cannot lock you out.

```bash
sudo install -d -m 0755 /etc/nftables.d
sed -e "s/FILL_IN_PUBLIC_INTERFACE/$PUBLIC_IFACE/" -e "s/FILL_IN_OTHER_NODES/$OTHER_NODES/" \
  deploy/k8s/hosting/firewall/hosting.nft.example | sudo tee /etc/nftables.d/hosting.nft >/dev/null
sudo nft -c -f /etc/nftables.d/hosting.nft
sudo systemd-run --collect --unit=hosting-firewall-rollback --on-active=2min \
  --timer-property=AccuracySec=1s /usr/sbin/nft delete table inet hosting
sudo nft -f /etc/nftables.d/hosting.nft
sudo nft list table inet hosting
```

The check is silent. `systemd-run` reports the running timer, and the list shows
both chains with your interface. Now open a **new** SSH session to the node and
run `sudo k3s kubectl get nodes` there. If both work within the two minutes,
stop the timer and load the rules at every start of the host.

```bash
sudo systemctl stop hosting-firewall-rollback.timer
sudo install -m 0644 deploy/k8s/hosting/firewall/hosting-firewall.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now hosting-firewall.service
sudo nft list table inet hosting
```

The service loads the same file again, and the list shows the table as before.
If the new SSH session does not open, wait for the timer, correct the file and
start again with the check.

For a later change, first copy the working file to
`/etc/nftables.d/hosting.nft.before`. Then let the timer run
`nft -f /etc/nftables.d/hosting.nft.before` instead of the delete command, so
the way back keeps the node protected.

### Create the wildcard record

In the Cloudflare zone of `APP_DOMAIN`, the operator sets:

- DNS record of type `A`, name `*`, content `ENTRANCE_IP`, **Proxied**. A name
  with its own record, such as the Studio, keeps that record. A zone can have
  only one use for `*`: do not reuse a domain whose wildcard already serves the
  [run target](./run-target-host.md).
- SSL/TLS mode **Full (strict)**.
- **Authenticated Origin Pulls** on. Cloudflare then shows its client
  certificate, and Traefik refuses every connection without it.
- **Always Use HTTPS** on, because the entrance has no port 80.

The last three settings apply to the whole zone. Check first that every other
origin of the zone has a valid certificate and answers with HTTPS.

### Create the origin certificate

Create the key on the node. Only the signing request leaves it.

```bash
sudo install -d -m 0700 /root/public-entrance
sudo openssl req -new -newkey rsa:2048 -nodes -subj "/CN=$APP_DOMAIN" \
  -addext "subjectAltName=DNS:$APP_DOMAIN,DNS:*.$APP_DOMAIN" \
  -keyout /root/public-entrance/origin.key -out /root/public-entrance/origin.csr
sudo cat /root/public-entrance/origin.csr
```

In Cloudflare open **SSL/TLS > Origin Server > Create Certificate**, choose **Use
my private key and CSR**, paste the request, and keep both names and the
validity of 15 years. Paste the certificate into the next command and end the
input with Ctrl+D.

```bash
sudo tee /root/public-entrance/origin.pem >/dev/null
sudo openssl x509 -in /root/public-entrance/origin.pem -noout -enddate -ext subjectAltName
```

Expect an end date in 15 years and both names. Browsers do not trust this
certificate. Only Cloudflare does, so every record must stay proxied.

### Create the two Secrets

```bash
sudo curl --fail --silent --show-error --output /root/public-entrance/cloudflare-ca.pem \
  https://developers.cloudflare.com/ssl/static/authenticated_origin_pull_ca.pem
sudo openssl x509 -in /root/public-entrance/cloudflare-ca.pem -noout -subject -enddate
sudo k3s kubectl -n kube-system create secret tls public-entrance-certificate \
  --cert=/root/public-entrance/origin.pem --key=/root/public-entrance/origin.key
sudo k3s kubectl -n kube-system create secret generic public-entrance-cloudflare-ca \
  --from-file=ca.crt=/root/public-entrance/cloudflare-ca.pem
sudo k3s kubectl -n kube-system get tlsstore,tlsoption
```

The subject names Cloudflare, both Secrets are reported as `created`, and the
list shows a `default` of each kind. The first Secret refuses a key that does
not belong to the certificate. Until both Secrets exist, Traefik refuses every
connection. Never store the Secrets in Git.

Cloudflare uses this client certificate for all its customers. It proves that a
request came through Cloudflare, not that it came through your zone. Each app
still checks its own users. The CA certificate expires on 1 November 2029, long
before the origin certificate. Replace the second Secret when Cloudflare
publishes its successor.

### Add a name

Put an Ingress with the exact host name beside the other manifests of the app
and list the file in its `kustomization.yaml`. Use `ingressClassName: traefik`.
Flux applies it. A name directly below `APP_DOMAIN` needs no DNS record, no
certificate and no change to the Studio.

- [App with its own host name](../../../deploy/k8s/hosting/lab/sample/nginx.yaml)
- [Short name that redirects to a fixed address](../../../deploy/k8s/hosting/lab/sample/redirect.yaml)

A host outside the wildcard domain needs its own certificate. This includes a
deeper name such as `a.b.example.test`, because the wildcard covers one level.
Create the certificate in the same way for that host, store it as a TLS Secret
in the namespace of the app, and name it under `spec.tls` of the Ingress. The
host also needs its own proxied DNS record, and its zone needs the settings
above.

### Check from outside

Set `APP_HOST` to the name of an app. Run this on a computer outside the
cluster, where `ENTRANCE_IP` is set as well.

```bash
curl --fail --silent --show-error --output /dev/null --write-out '%{http_code}\n' "https://$APP_HOST/"
curl --insecure --connect-timeout 5 --resolve "$APP_HOST:443:$ENTRANCE_IP" "https://$APP_HOST/"
```

The first command goes through Cloudflare and prints the status of the app,
usually `200`. The second one goes around Cloudflare and must fail with a
timeout. Run the second command on the entrance node too. The firewall does not
apply to the node itself, so the request reaches Traefik and must fail with
`certificate required`.

If the first command fails, check the label and the firewall for error 522, the
certificate for error 526, and Authenticated Origin Pulls for error 520 or 525.
`sudo k3s kubectl -n kube-system logs deployment/traefik` names a missing
Secret. After a successful check, remove the working copies of the key and the
certificate:

```bash
sudo rm -r /root/public-entrance
```

An older installation may still send a hosted app through the Caddy of the
Studio. Add the Ingress of the app, delete its own DNS record so that the
wildcard applies, repeat the check, and then remove its block from that Caddy.

### Renew the Cloudflare ranges

The ranges in the Traefik values and in the firewall come from
`deploy/compose/monolith-networked/cloudflare-ips.caddy`. After a release that
changes them, copy `ingress.yaml` to the environment repository and load the new
firewall file. Developers write both files with
`deploy/k8s/hosting/update-cloudflare-ranges`, after `update-cloudflare-ips.sh`
has refreshed the source.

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
member loss. One node carries the public entrance (section 4), so etcd
quorum does not provide failover for it. Use a unique hostname, the pinned k3s version,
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
on the first VM and publish no container on port 443, because this VM carries
the entrance. Give the fixture Git repository the production
`clusters/hosting/` layout. Use separate disposable backup destinations
for the two rclone remotes if owner cloud credentials are unavailable.

After successful Flux bootstrap, label the first VM as in section 4. The lab has
no Cloudflare. A test CA signs the certificate of the entrance and plays the
client CA of Cloudflare. Run this on the first VM.

```bash
sudo k3s kubectl label node "$(hostname)" hosting.studio.io/ingress=true
openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj "/CN=Lab CA" -keyout lab-ca.key -out lab-ca.pem
for name in entrance client; do
  openssl req -new -newkey rsa:2048 -nodes -subj "/CN=$name" -keyout "$name.key" -out "$name.csr"
  printf 'subjectAltName=DNS:*.example.test\n' > "$name.ext"
  openssl x509 -req -days 2 -in "$name.csr" -CA lab-ca.pem -CAkey lab-ca.key \
    -CAcreateserial -extfile "$name.ext" -out "$name.pem"
done
sudo k3s kubectl -n kube-system create secret tls public-entrance-certificate \
  --cert=entrance.pem --key=entrance.key
sudo k3s kubectl -n kube-system create secret generic public-entrance-cloudflare-ca \
  --from-file=ca.crt=lab-ca.pem
sudo k3s kubectl -n kube-system rollout status deployment/traefik --timeout=300s
```

OpenSSL reports two signed certificates, both Secrets are created, and Traefik
is rolled out. Then publish
[the sample](../../../deploy/k8s/hosting/lab/sample/) as
`clusters/hosting/sample/` and add it as a resource in the root. The clock of
five minutes starts when the fixture commit is pushed. Set `LAB_ENV_CHECKOUT` to
the disposable Git checkout after bootstrap and `LAB_ENTRANCE_IP` to the address
of the first VM. Run the following on the same VM, in the folder with the test
certificates and the checkout of this repository in `STUDIO_CHECKOUT`. Each
command that changes Git operates on the disposable repository.

```bash
git -C "$LAB_ENV_CHECKOUT" pull --ff-only
cp -R "$STUDIO_CHECKOUT/deploy/k8s/hosting/lab/sample" "$LAB_ENV_CHECKOUT/clusters/hosting/"
printf '  - sample\n' >> "$LAB_ENV_CHECKOUT/clusters/hosting/kustomization.yaml"
git -C "$LAB_ENV_CHECKOUT" add clusters/hosting
git -C "$LAB_ENV_CHECKOUT" commit -m 'Add sample site'
started=$(date +%s)
git -C "$LAB_ENV_CHECKOUT" push
revision=$(git -C "$LAB_ENV_CHECKOUT" rev-parse HEAD)
sudo k3s kubectl -n hosting-sites wait --for=create deployment/sample-nginx --timeout=300s
sudo k3s kubectl -n hosting-sites rollout status deployment/sample-nginx --timeout=300s
sudo k3s kubectl -n flux-system get kustomization flux-system -o jsonpath='{.status.lastAppliedRevision}{"\n"}'
entrance() {
  curl --silent --show-error --cacert lab-ca.pem --resolve "$1:443:$LAB_ENTRANCE_IP" "https://$1/" "${@:2}"
}
entrance sample.example.test --fail --cert client.pem --key client.key
elapsed=$(($(date +%s) - started))
printf 'Expected revision %s, elapsed %ss\n' "$revision" "$elapsed"
test "$elapsed" -le 300
entrance go.example.test --cert client.pem --key client.key --output /dev/null \
  --write-out '%{http_code} %{redirect_url}\n'
entrance sample.example.test
```

Git prints the fixture commit and push. Wait reports that the deployment was
created and rollout completed. Flux reports the same revision as `$revision`.
The first request returns the nginx welcome page with certificate validation
enabled. The time test exits zero when the entire reconciliation and HTTPS
request takes at most five minutes. The short name prints
`302 https://sample.example.test/`. The last request has no client certificate
and must fail with `certificate required`.

Record the output from the snapshot and join checks in sections 5 and 6
before destroying the VMs. The fixture stays outside the production Flux root.
