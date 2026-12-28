# Studio on k3s: cluster setup, GitOps deploy and rollback

The Studio package for Kubernetes lives in [`deploy/k8s/`](../../../deploy/k8s/README.md)
(AGT-5030). DEV is its first installation, on the k3s of KORI (owner decisions
E4 and E6 of 13 December 2026); PROD follows in its own card. Deploys use GitOps
(E3): a deploy is a commit of release digests to the private environment
repository, and Flux in the cluster applies it. Agents never hold cluster-admin
rights, and no Studio object needs a ClusterRole.

This runbook lists the steps the operator runs once with cluster-admin rights.
The package installs nothing by itself. The DEV installation on KORI, with
its runner roles, deploy scripts and isolation check, follows
[Install AGT-DEV on the k3s of KORI](../agt-dev/install.md) (AGT-5033); the
pull, source and deploy identities are in
[DEV and PROD identities](dev-prod-identities.md) (AGT-5031).

## Package

| Path | Content | Applied by |
|---|---|---|
| `deploy/k8s/base/` | Deployments, Services, Ingress, PersistentVolumeClaim, ConfigMaps, Secret references, NetworkPolicies, ServiceAccount and Role of the Studio | Flux |
| `deploy/k8s/overlays/dev/`, `deploy/k8s/overlays/prod/` | Namespace, hostname, ingress, storage and runtime class, replicas, resources; DEV quota, slots and the coding and review runner roles | Flux |
| `deploy/k8s/cluster/dev/`, `deploy/k8s/cluster/prod/` | Namespaces and the namespace-scoped applier identity of Flux | Operator, once |
| `deploy/k8s/flux/environment-repository/` | Template of the private environment repository (`clusters/dev/`, `clusters/prod/`) | Operator copies it once |
| `deploy/k8s/release-images.json` | Release image digests, format in [`release-images.md`](../../../deploy/k8s/release-images.md) | Release workflow step, applied by the owner ([deploy](#deploy)) |
| `deploy/k8s/scripts/` | `publish-images`, `write-env` and `check-dev-isolation` of the DEV install | Operator ([DEV install](../agt-dev/install.md)) |

## Prerequisites

- k3s v1.37 with the bundled Traefik and ServiceLB switched off. On KORI this
  is the state of the host.
- The runtime classes of the overlays exist: `kubectl get runtimeclass kata`.
  The overlays run the API, which starts agent CLIs and build gates, with
  `runtimeClassName: kata`. Change `settings.yaml` of the overlay if the
  cluster names the class differently.
- `kubectl`, `helm` 3 and the `flux` CLI v2.10 on the operator machine.
- A private Git repository for the environment, readable by the cluster.

## One-time cluster setup

Run each step once per cluster. The examples use DEV; for PROD replace `dev`
with `prod`.

### 1. Ingress controller

The Studio Ingress replaces the Compose edge. Install Traefik into namespace
`traefik` with IngressClass `traefik`; both names are overlay settings
(`ingressClassName` and the namespace in the NetworkPolicy patches). With
ServiceLB off, Traefik takes ports 80 and 443 of the node through host ports
and keeps the client address:

```sh
helm repo add traefik https://traefik.github.io/charts
helm repo update traefik
helm upgrade --install traefik traefik/traefik --version 43.2.0 \
  --namespace traefik --create-namespace \
  --set service.type=ClusterIP \
  --set ports.web.hostPort=80 \
  --set ports.websecure.hostPort=443 \
  --set ingressClass.name=traefik \
  --set ingressClass.isDefaultClass=false
```

The controller forwards from the pod network. The overlays therefore set
`Security__TrustedProxyAddresses` of the API and `STUDIO_TRUSTED_PROXIES` of
the frontend to the k3s pod range `10.42.0.0/16`; change both if the cluster
uses another `--cluster-cidr`. The NetworkPolicies of the package admit only
the `traefik` namespace to the API and frontend, so no other pod can forward a
client address. k3s enforces NetworkPolicies with its embedded controller.

The Compose edge also sets HSTS, `X-Content-Type-Options` and
`Referrer-Policy` on every response and, on a public Cloudflare install,
requires the Authenticated Origin Pull certificate. Configure the same policy
in the controller before a public hostname points at it. Both overlays keep
`Security__PublicCloudflareEdge=false` until then.

### 2. Storage class

The overlays use the k3s `local-path` class. Check it and its folder mode:

```sh
kubectl get storageclass local-path
kubectl -n kube-system get configmap local-path-config -o jsonpath='{.data.setup}'
```

The setup script must create volume folders with `mkdir -m 0777`, the k3s
default. The init containers run as the Studio users (10001 and 1654) and lay
out the folders like `setup.sh` does for Compose; `local-path` volumes ignore
`fsGroup`. The API, Operations Server and Operations Agent share the
ReadWriteOnce volume `studio-data` and therefore run on one node (required pod
affinity). Another class must offer the same: a writable volume root or
`fsGroup` support, on one node.

### 3. Environment repository and Flux bootstrap

Copy the template into the private environment repository and commit it:

```sh
cp -R deploy/k8s/flux/environment-repository/. /path/to/environment-repository/
```

Its [README](../../../deploy/k8s/flux/environment-repository/README.md) says
which identity may write which folder; set up those repository rules now.
Then bootstrap Flux on the cluster from the DEV folder. Bootstrap creates the
`flux-system` namespace, the Flux CRDs and controllers, and commits
`clusters/dev/flux-system/`:

```sh
flux bootstrap git \
  --url=ssh://git@github.com/<organisation>/<environment-repository>.git \
  --branch=main \
  --path=clusters/dev \
  --version=v2.10.2
```

Until steps 4 and 5 are done, `flux get kustomizations` reports
Kustomization `studio-dev` as failing (missing applier or source secret). That
is expected; Flux retries every two minutes.

### 4. Namespaces and the applier identity

```sh
kubectl apply -k deploy/k8s/cluster/dev
```

This creates the namespaces `studio-dev` and `studio-dev-jobs` (PROD:
`studio-prod`) with the restricted Pod Security Standard, the ServiceAccount
`studio-dev-applier` in `flux-system` and its Role and RoleBinding in
`studio-dev`. Kustomization `studio-dev` impersonates that ServiceAccount, so a
release can change only namespaced Studio objects in `studio-dev`.

### 5. Secrets

The package references Secrets by name and never carries values. Create them
from files, so no value appears on a command line. The file formats are those
`deploy/compose/monolith-networked/setup.sh` writes for Compose.

| Secret | Namespace | Keys | Content |
|---|---|---|---|
| `studio-source-read` | `flux-system` | `username`, `password` | Read-only clone credential of the Studio repository (AGT-5031) |
| `studio-registry-pull` | `studio-dev` | `.dockerconfigjson` | Image pull secret of `ghcr.io/agent-orc` (pull identity from AGT-5031) |
| `studio-bootstrap` | `studio-dev` | `code` | Installer code, `openssl rand -hex 24` |
| `studio-secrets-kek` | `studio-dev` | `studio-secrets.kek` | Secret store key, `openssl rand -base64 32` |
| `studio-host-ca` | `studio-dev` | `ca` | Host certificate CA, `ssh-keygen -q -t ed25519 -N '' -f host-ca/ca` |
| `studio-backup-key` | `studio-dev` | `backup.key` | Backup key, `openssl rand -base64 32` |
| `studio-backup-target` | `studio-dev` | `ssh.key`, `known_hosts` or `s3-access-key-id`, `s3-secret-access-key` | Optional off-host backup target |
| `studio-dev-tls` | `studio-dev` | `tls.crt`, `tls.key` | Certificate of the DEV hostname |

```sh
kubectl -n flux-system create secret generic studio-source-read \
  --from-file=username=./source-user --from-file=password=./source-token
kubectl -n studio-dev create secret generic studio-registry-pull \
  --type=kubernetes.io/dockerconfigjson --from-file=.dockerconfigjson=./pull-config.json
kubectl -n studio-dev create secret generic studio-bootstrap --from-file=code=./bootstrap-code
kubectl -n studio-dev create secret generic studio-secrets-kek --from-file=studio-secrets.kek=./secrets.kek
kubectl -n studio-dev create secret generic studio-host-ca --from-file=ca=./host-ca/ca
kubectl -n studio-dev create secret generic studio-backup-key --from-file=backup.key=./backup.key
kubectl -n studio-dev create secret tls studio-dev-tls --cert=./tls.crt --key=./tls.key
```

The image pull secret is attached to the Studio ServiceAccount `agent-studio`.
Escrow the secret store key and the backup key apart from the cluster, as for
Compose ([backup and restore](studio-backup-restore.md)).

## Deploy

Each release builds its images once and tags them with its release id
`v<version>`. A step of the release workflow records their digests in
`release-images.json` and attaches the file to the GitHub release
([format](../../../deploy/k8s/release-images.md)). Agents may not change
`.github/workflows/`, so the owner applies that step from the patch handed over
with AGT-5030. The step calls `deploy/k8s/release_images.py record` to write
the record and `deploy/k8s/release_images.py check --released` to refuse an
unreleased or malformed one
([commands](../../../deploy/k8s/release-images.md)). For a release made before
the patch is applied, run the same two commands by hand and attach the file.
A deploy turns that record into one commit of the environment repository:

```sh
python3 deploy/k8s/release_images.py environment ./release-images.json \
  --environment dev --output /path/to/environment-repository/clusters/dev/studio/release.env
git -C /path/to/environment-repository commit -am 'Deploy v<version> to dev'
git -C /path/to/environment-repository push
```

The command refuses a record without release digests. The commit changes only
`clusters/dev/studio/release.env`. For DEV,
`deploy/k8s/scripts/write-env --release v<version> --env dev` performs these
steps as `studio-dev-deployer` and checks the changed path against the
authorization matrix first ([DEV install, step 7](../agt-dev/install.md#7-deploy-the-release-to-dev)). Flux then:

1. reconciles `clusters/dev` and copies release id, commit and digests into
   GitRepository `studio-dev` and Kustomization `studio-dev` (ConfigMap
   `studio-dev-release` in `flux-system` keeps the applied record);
2. fetches `deploy/k8s/` of the Studio repository at that exact commit;
3. applies `deploy/k8s/overlays/dev` with every image replaced by its release
   digest, as `studio-dev-applier`, and waits for the workloads to be ready.

Follow it with `flux get kustomizations studio-dev` and
`kubectl -n studio-dev rollout status deployment/api`. The API is replaced with
`Recreate`: the old pod releases the serving lock before the new one starts, so
the Studio is unavailable for the API start, as with the Compose switch.

PROD uses `--environment prod` and `clusters/prod/studio/release.env`. Only an
approved promotion writes that file: the Release manager proposes it after the
24-hour DEV soak and confirms it (E1, E2).

The owner can hold every deploy: `flux suspend kustomization studio-dev`
stops Flux from applying further commits; `flux resume kustomization
studio-dev` continues.

## Rollback

Revert the deploy commit and push:

```sh
git -C /path/to/environment-repository revert --no-edit <deploy-commit>
git -C /path/to/environment-repository push
```

Flux applies the previous release record: its commit of the package and its
image digests. The serving-generation checks of the API apply as for Compose
([networked deploy](networked-deploy.md#serving-generation)): an earlier API
image that cannot take custody of the workspace does not start, and the pod
stays unready. Then deploy a release that can, and restore the workspace from
backup only if the release notes say so.

## Services left out of the cluster

Every service of the networked Compose stack maps to a workload of the
package; the manifests name it in the annotation `agent-studio/compose-services`.
These services and Compose files have no workload, for the reason given:

| Compose service or file | Reason |
|---|---|
| `quality-studio` | Optional `quality` profile. Its image (`QUALITY_STUDIO_IMAGE`) is not built by this repository's release, so it cannot be pinned by a release digest, and it reads the runner checkout root of the host. |
| `api-runtime-compatibility` | Template service of `runtime-compatibility.yaml`, extended by `api`. It records the release of the SSH gate host, which the networked Compose deploy writes on the server host. The cluster has no gate host binding yet; `runtime-compatibility/` stays empty and read-only for the API. |
| `compose.runner-host.yaml` | Places the Studio containers in the host cgroup slice `studio.slice` beside runners on one Docker host. In the cluster, pod requests and limits and the DEV ResourceQuota take that role. |
| `compose.backup-mount.yaml` | Mounts a host file system as backup target. Use the `sftp` or `s3` target through Secret `studio-backup-target` instead. |

Differences to the Compose stack that later cards close:

- Hosted Git provisioning and preview host settings are installation-specific.
  DEV rehearsals use external DEV-owned Git remotes.
- The optional backup target Secret can supply `rclone.conf` for an
  explicitly configured rclone remote.

- The Operations Server is not published on host loopback port 5081. The DEV
  runner roles run in the cluster (AGT-5033) and need no host agent, so it
  stays cluster-internal; a host agent outside the cluster still has no
  route to it.
- Web bundles of earlier releases (`/srv/retained`) are staged only by the
  networked Compose deploy; in the cluster the folder is empty, so tabs opened
  before a deploy reload their shell. Quick interface changes (`/srv/live`)
  are not mounted in the cluster, so the interface always comes from the image.
- The scheduled backup covers workspace, home, projects, host certificates and
  Operations data. The Compose stack folder, Caddy data and origin-pull
  certificates do not exist in the cluster; the environment repository and the
  controller hold their equivalents.
- The Operations Agent has no health endpoint and therefore no probe; Kubernetes
  restarts it when it exits.
