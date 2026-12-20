# Install AGT-DEV on the k3s of KORI

AGT-DEV is the separate DEV installation of AGT-4893. It runs on the k3s
already installed on KORI (owner decision E4 of 13 December 2026) and is
deployed through Flux (E3): a deploy is a commit of release digests to the
environment repository, and Flux in the cluster applies it. This runbook
installs DEV from the Studio package of AGT-5030 with the identities of
AGT-5031, enrolls one coding and one review runner role, and ends with the
isolation check. The operator runs it after AGT-5033 is accepted. Rehearsal
projects, soak and recovery probes are in [DEV rehearsal and receipts](receipts.md)
(AGT-5034). Automatic deploys of green waves follow in AGT-5035. Nothing here changes AGT-PROD.

## What DEV is

| Part | Value | Source |
|---|---|---|
| Namespace | `studio-dev` (DEV fixture Jobs in `studio-dev-jobs`) | [`deploy/k8s/cluster/dev`](../../../deploy/k8s/cluster/dev/kustomization.yaml) |
| Origin | `https://studio-dev.kori.internal`, Traefik ingress, TLS Secret `studio-dev-tls` | [`deploy/k8s/overlays/dev`](../../../deploy/k8s/overlays/dev/kustomization.yaml) |
| State | PersistentVolumeClaims `studio-data` (50 GiB, Studio state) and `runner-state` (100 GiB, runner slots), class `local-path` | `settings.yaml`, `runners.yaml` of the overlay |
| Cap | ResourceQuota `studio-dev-pilot-cap`: 8 cores and 16 GiB for requests and limits (AGT-4893 D3) | `resource-quota.yaml` |
| Runner roles | Deployments `runner-coding` and `runner-review`, one slot each (ConfigMap `studio-execution-slots`) | [`runners.yaml`](../../../deploy/k8s/overlays/dev/runners.yaml) |
| Release | `clusters/dev/studio/release.env` of the environment repository, applied by Kustomization `studio-dev` | [environment repository](../../../deploy/k8s/flux/environment-repository/README.md) |
| Identities | `studio-release-builder`, `studio-dev-puller`, `studio-dev-deployer`, `flux-dev`, `agt-dev-github-app`, `dev-coding-runner`, `dev-review-runner`, `studio-op-agt-dev` | [DEV and PROD identities](../setup/dev-prod-identities.md) |

The limits of every pod fit the quota while every rolling workload runs one
extra pod, which a worker rollout needs:

| Workload | CPU limit | Memory limit | Pods during a rollout |
|---|---|---|---|
| `api` (Recreate, Kata) | 1 | 4 GiB | 1 |
| `frontend` | 250m | 256 MiB | 2 |
| `operations-server`, `operations-agent` (Recreate) | 250m each | 512 MiB, 256 MiB | 1 each |
| `runner-coding` (Kata) | 1 | 2 GiB | 2 |
| `runner-review` (Kata) | 2 | 2.5 GiB | 2 |
| Total | 8 | 14.25 GiB | |

A review worker needs two cores; the review role reads its quota from the
pod's `cpu.max`. The package test (`deploy/k8s/tests/k8s-package.test.sh`)
fails when a change breaks this sum.

## Before you start

- Operator machine: `kubectl` with cluster-admin rights on KORI, `helm` 3,
  `flux` v2.10, `git`, `python3`, `node` (the authorization matrix), `gh`,
  and for publishing images `docker` and `regctl`.
- The identities of AGT-5031 exist
  ([DEV and PROD identities](../setup/dev-prod-identities.md), sections 2 to 4):
  - the `studio-release-builder` token in an owner-only file outside this
    repository;
  - the read-only `studio-dev-puller` token;
  - the `studio-dev-deployer` SSH key, added to the environment repository
    as a deploy key with write access, and the `prod-folder` ruleset that
    refuses its pushes to `clusters/prod/`;
  - the DEV provider accounts, metered as `agt-dev`.
- The release to install has a `release-images.json` attached to its GitHub
  release ([format](../../../deploy/k8s/release-images.md)); it names the
  digests of the API, web, Operations Server, Operations Agent and runner
  (`agent-host`) images.

## Install

Run every step from a checkout of this repository at the release you
install. Replace `v<version>` with the release id.

### 1. Check KORI

```sh
kubectl version
kubectl get runtimeclass kata
kubectl get storageclass local-path
kubectl -n kube-system get configmap local-path-config -o jsonpath='{.data.setup}'
```

k3s must be v1.37 with the bundled Traefik and ServiceLB off, the `kata`
runtime class must exist, and the `local-path` setup script must create
folders with `mkdir -m 0777`
([k3s runbook, prerequisites and storage class](../setup/k3s-install.md#prerequisites)).
PROD's KORI coding and review runners keep running in Docker beside the
cluster; the DEV quota keeps their capacity free.

### 2. Name and certificate of the DEV origin

`studio-dev.kori.internal` must resolve to KORI on the operator network and
inside the cluster: the runner pods reach the DEV control plane through the
ingress, like any enrolled host. Check from a pod:

```sh
kubectl run dns-check --rm -it --restart=Never --image=busybox:1.37 -- nslookup studio-dev.kori.internal
```

If the name does not resolve in the cluster, add it to the k3s CoreDNS with
the address of KORI on the network Traefik listens on:

```sh
kubectl -n kube-system apply -f - <<'EOF'
apiVersion: v1
kind: ConfigMap
metadata:
  name: coredns-custom
  namespace: kube-system
data:
  studio-dev.override: |
    hosts {
      <KORI address> studio-dev.kori.internal
      fallthrough
    }
EOF
```

Obtain the certificate of `studio-dev.kori.internal` (`tls.crt`, `tls.key`).
If a private CA issued it, keep its certificate as `ca.crt`; step 5 hands it
to the runner pods.

### 3. Ingress controller, environment repository and Flux

Follow steps 1 and 3 of the
[k3s runbook](../setup/k3s-install.md#one-time-cluster-setup):

1. Install Traefik into namespace `traefik` with IngressClass `traefik`
   (the `helm upgrade --install` command there).
2. Copy `deploy/k8s/flux/environment-repository/` into the private
   environment repository, commit it, and set up the repository rules of its
   README.
3. Bootstrap Flux from the DEV folder with the command of the k3s runbook
   (`flux bootstrap git ... --path=clusters/dev`). Bootstrap commits
   `clusters/dev/flux-system/`, so it runs with a key that may push. Then
   give the cluster only the read-only `flux-dev` key
   ([DEV and PROD identities, section 2, step 6](../setup/dev-prod-identities.md#2-environment-repository-and-registry-owner))
   and remove the bootstrap key from the repository's deploy keys:

   ```sh
   flux create secret git flux-system \
     --url=ssh://git@github.com/<organisation>/<environment-repository>.git \
     --private-key-file=<flux-dev private key>
   flux reconcile source git flux-system
   ```

   Kustomization `studio-dev` fails until steps 4 and 7 are done; Flux
   retries every two minutes.

### 4. Namespaces and the applier identity

```sh
kubectl apply -k deploy/k8s/cluster/dev
```

This creates `studio-dev` and `studio-dev-jobs` with the restricted Pod
Security Standard and the namespace-scoped applier `studio-dev-applier` that
Flux impersonates. No Studio component and no agent gets cluster-admin
rights.

### 5. Secrets

Create the Secrets of
[k3s runbook step 5](../setup/k3s-install.md#5-secrets) in `studio-dev` from
files: `studio-source-read` (in `flux-system`), `studio-registry-pull` (the
`studio-dev-puller` token as `.dockerconfigjson`), `studio-bootstrap`,
`studio-secrets-kek`, `studio-host-ca`, `studio-backup-key`, optionally
`studio-backup-target`, and `studio-dev-tls`. For a private CA also:

```sh
kubectl -n studio-dev create secret generic studio-dev-ca --from-file=ca.crt=./ca.crt
```

The runner pods add it to their trust bundle; without it they use the public
CAs of the image. Escrow the secret store key and the backup key apart from
the cluster.

### 6. Publish the release images

```sh
gh release download v<version> --repo agent-orc/agent-studio --pattern release-images.json
deploy/k8s/scripts/publish-images --release v<version> --dry-run
STUDIO_REGISTRY_TOKEN_FILE=<path of the studio-release-builder token> \
  deploy/k8s/scripts/publish-images --release v<version>
```

The images must be present locally as `<repository>:v<version>`, built once
by the release (for example loaded from its candidate image artifact). The
script logs in as `studio-release-builder` with a temporary Docker
configuration, refuses before the first push if any release tag in the
registry holds another digest (a release tag never moves), pushes the
missing tags, and checks that every tag resolves to the digest of
`release-images.json`. When the release workflow already published the
images, the script only verifies them. Set `STUDIO_REGISTRY_USER` if the
registry account is not named `studio-release-builder`.

### 7. Deploy the release to DEV

```sh
git clone ssh://git@github.com/<organisation>/<environment-repository>.git env-repo
deploy/k8s/scripts/write-env --release v<version> --env dev --repository env-repo --dry-run
STUDIO_ENV_REPO_KEY_FILE=<path of the studio-dev-deployer key> \
  deploy/k8s/scripts/write-env --release v<version> --env dev --repository env-repo
```

The dry run writes a copy of `clusters/dev/` with the new `release.env` to a
temporary folder and prints it; nothing is committed. The deploy writes
`clusters/dev/studio/release.env`, asks the authorization matrix whether
`studio-dev-deployer` may write the changed path, commits it as
`studio-dev-deployer` and pushes it with the deploy key. A refused push
undoes the local commit. `--env prod` is refused: only an approved promotion
(AGT-5036) writes `clusters/prod/`. Then follow Flux:

```sh
flux get kustomizations studio-dev
kubectl -n studio-dev get pods
kubectl -n studio-dev rollout status deployment/api
```

`api`, `frontend`, `operations-server` and `operations-agent` become ready.
The runner pods stay unready and log
`pod admission closed: no free runner slot (a (not enrolled), b (not enrolled))`
until step 9.

### 8. First sign-in and DEV identities

1. Open `https://studio-dev.kori.internal` and sign in with the installer
   code of `studio-bootstrap`.
2. Create the DEV GitHub App and install it on the rehearsal repositories
   only ([DEV and PROD identities, section 1](../setup/dev-prod-identities.md#1-github-apps-owner)).
3. Create the DEV operator token and the `agt-dev` studio-op profile
   ([section 3](../setup/dev-prod-identities.md#3-two-studio-op-profiles-owner)).

### 9. Enroll the DEV runner roles

Each role has two slot identities, `a` and `b`. A pod runs as one of them;
during a rollout the new pod takes the other one, so the old pod keeps its
leases under its own identity. Enroll all four against the DEV origin only,
from inside the waiting runner pods, so the enrollment files land in the
slot folders on `runner-state` and never leave the cluster:

```sh
for role in coding review; do
  for slot in a b; do
    kubectl -n studio-dev exec -it deploy/runner-$role -c runner -- \
      env RUNNER_ENROLLMENT_CONFIG_DIR=/var/lib/agent-host/$role/slots/$slot \
      dotnet /opt/agent-host/agent-host.dll --request-enrollment https://studio-dev.kori.internal \
      --name kori-dev-$role-$slot --purpose $role
  done
done
```

Each command prints a request code and waits. In DEV Studio, open **Needs
you > Host enrollment**, compare the code, check that the purpose is
`coding` or `review`, and approve with a passkey or authenticator. Approve
no PROD project: the requests carry none, and AGT-5034 binds the rehearsal
projects to these identities (**Settings > Access > Runners > Edit
projects**) when it creates them. Never use a PROD enrollment code or a PROD
runner credential here; PROD's Task Server has no record of these
identities, so they cannot claim PROD work.

Within a few seconds each runner pod takes slot `a`, acknowledges the
release and becomes ready:

```sh
kubectl -n studio-dev get pods -l 'app.kubernetes.io/name in (runner-coding,runner-review)'
kubectl -n studio-dev logs deploy/runner-review -c runner | grep 'pod release acknowledged'
```

### 10. Sign in the DEV provider accounts

Sign in the DEV accounts (`agt-dev`) once per role, inside its pod, with the
provider CLI as in the
[CLI re-login runbook](../setup/cli-relogin-runbook.md); for example
`kubectl -n studio-dev exec -it deploy/runner-coding -c runner -- codex login`.
The login lands in the role's home on `runner-state`
(`CLAUDE_CONFIG_DIR` and `CODEX_HOME` under `/var/lib/agent-host/<role>/home`)
and survives rollouts. Never copy a PROD provider credential into DEV
([section 4](../setup/dev-prod-identities.md#4-provider-accounts-and-the-dev-live-probe-cap)).
**Execution Hosts** in DEV Studio then shows both roles with provider
authentication **OK**.

### 11. Run the isolation check

Collect the inventory below, then:

```sh
deploy/k8s/scripts/check-dev-isolation --inventory dev-isolation.json
```

Exit 0 and five `ok` lines mean DEV is isolated. Keep the inventory and the
output with the deploy record of the release.

### 12. Run the DEV Kubernetes fixture

AGT-5039 adds an explicit fixture command to the standalone Task Server.
Run it on an operator-controlled Linux machine with the current KORI k3s
context, the built `task-server` binary (or the .NET SDK and this checkout),
`regctl`, and a private IPv4 address reachable from the Kata Pod. Allow TCP
5085 from the fixture Pod network to that address. Choose a quiet DEV window
with one core and 1 GiB of physical headroom for the fixture quota, including
Kata overhead, inside the existing DEV capacity reservation. The fixture
neither claims Studio tasks nor needs Git or model credentials.

Apply the namespace from step 4, then the separate DEV Jobs overlay as the
operator. The normal Flux applier in `studio-dev` has no access to this
namespace. Verify the restricted identity and quota:

```sh
kubectl apply -k deploy/k8s/cluster/dev
kubectl apply -k deploy/k8s/overlays/dev/jobs
kubectl get runtimeclass kata
kubectl -n studio-dev-jobs get resourcequota studio-dev-fixture-cap
kubectl auth can-i create jobs.batch -n studio-dev-jobs --as=system:serviceaccount:studio-dev-jobs:studio-job-runner
kubectl auth can-i get nodes --as=system:serviceaccount:studio-dev-jobs:studio-job-runner
kubectl auth can-i get secrets -n studio-dev-jobs --as=system:serviceaccount:studio-dev-jobs:studio-job-runner
```

Expect `yes`, `no`, `no` for the three authorization checks. The quota caps
one Job and one Pod and bounds requests and limits. Retain the output with
the fixture record.

Set `CALLBACK_IP` to the operator machine's reachable private IPv4 address.
The overlay denies ingress and egress by default. Allow only start-grant
callback traffic to the chosen address and port for this fixture:

```sh
: "${CALLBACK_IP:?Set CALLBACK_IP to the operator machine private IPv4 address}"
kubectl apply -f - <<EOF
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata:
  name: fixture-start-callback
  namespace: studio-dev-jobs
spec:
  podSelector:
    matchExpressions:
      - key: studio.agent/attempt-id
        operator: Exists
  policyTypes: [Egress]
  egress:
    - to:
        - ipBlock:
            cidr: ${CALLBACK_IP}/32
      ports:
        - protocol: TCP
          port: 5085
EOF
```

Create a protected, persistent fixture directory with a distinct attempt ID
for this run. Resolve the public curl fixture image to an immutable digest
once, and retain the digest for any restart. Obtain a short-lived token of
`studio-job-runner` and the API's CA from the operator context. The token is
used only by the controller; the Pod has no Kubernetes access token.

```sh
umask 077
ATTEMPT_ID=dev-fixture-001
FIXTURE_STATE="$HOME/.local/state/studio-dev-jobs/$ATTEMPT_ID"
mkdir -p "$FIXTURE_STATE"
if [ ! -s "$FIXTURE_STATE/image" ]; then
  FIXTURE_DIGEST=$(regctl image digest docker.io/curlimages/curl:8.12.1) &&
    printf 'docker.io/curlimages/curl@%s\n' "$FIXTURE_DIGEST" > "$FIXTURE_STATE/image"
fi
kubectl -n studio-dev-jobs create token studio-job-runner --duration=15m > "$FIXTURE_STATE/api-token"
kubectl config view --minify --flatten --raw -o jsonpath='{.clusters[0].cluster.certificate-authority-data}' | base64 -d > "$FIXTURE_STATE/api-ca.crt"
KUBERNETES_API=$(kubectl config view --minify -o jsonpath='{.clusters[0].cluster.server}')
```

Run the fixture controller from the repository root. It opens only the
fixture's start-grant listener, submits one Job, waits for its result, writes
the result and acknowledgement to the ledger, and verifies foreground
cleanup. The private callback carries only the one-use fixture grant, which
is bound to the observed Pod UID. Keep the listener inside the DEV network.

```sh
SSL_CERT_FILE="$FIXTURE_STATE/api-ca.crt" dotnet run --no-launch-profile --project task-server -- kubernetes-fixture \
  "$FIXTURE_STATE" "$ATTEMPT_ID" "$(cat "$FIXTURE_STATE/image")" \
  "$KUBERNETES_API" "$FIXTURE_STATE/api-token" "http://$CALLBACK_IP:5085/start" "http://0.0.0.0:5085"
```

Exit 0 and two lines of this form prove the fixture's successful result and
verified cleanup (UID, Job name and digest vary):

```text
studio-fixture-ok:<pod-uid>
fixture state=Acknowledged job=studio-fixture-<name-hash> digest=sha256:<result-digest> cleanup=verified
```

Verify the Job and Pod are gone, and retain the result file and redacted
ledger state with the operator evidence:

```sh
kubectl -n studio-dev-jobs get jobs,pods -l "studio.agent/attempt-id=$ATTEMPT_ID"
```

Expect `No resources found in studio-dev-jobs namespace.` The ledger has
state `Acknowledged`, `cleanupComplete` true and the same result digest.
The `.result` file contains the granted Pod UID. The ledger also contains
an attempt-scoped grant token, so redact `grantToken` from exported evidence.
The directory itself stays protected.

Exit 1 with `fixture state=Lost` means the fixture reached a typed
infrastructure failure and cleanup was verified. Exit 2 with
`fixture incomplete` means reconciliation or cleanup is unfinished. Retain
the state directory and repeat the same command with the same attempt ID,
image and callback URL after API recovery (refresh the token if needed).
The controller looks up by attempt label and adopts the same Job. It never
creates a second Job for a recorded completed or lost fence. For cancellation,
stop the foreground controller and repeat the command with `--cancel` as the
last argument. Expect `fixture state=Cancelled` for an active fixture, or its
existing terminal state. A cancellation whose create or delete is still
uncertain returns exit 2 until reconciliation confirms foreground cleanup.
Use a new attempt ID for a separately admitted operator fixture after a
terminal outcome.

After the final verified result or cancellation, remove the temporary
callback policy and token file:

```sh
kubectl -n studio-dev-jobs delete networkpolicy fixture-start-callback
rm "$FIXTURE_STATE/api-token"
```

## Isolation check

`check-dev-isolation` decides from an inventory of what the install
produced and from the authorization matrix
(`deploy/identities/authorization-matrix.json`). The format is the example in
[`deploy/k8s/tests/fixtures/dev-isolation/inventory.json`](../../../deploy/k8s/tests/fixtures/dev-isolation/inventory.json).
Collect each field as follows.

| Field | Command or source |
|---|---|
| `dev.origin`, `dev.namespace` | `https://studio-dev.kori.internal`, `studio-dev` |
| `dev.release` | `kubectl -n flux-system get configmap studio-dev-release -o jsonpath='{.data.STUDIO_RELEASE} {.data.STUDIO_COMMIT}'` |
| `dev.stateVolumes` | For `studio-data` and `runner-state`: `kubectl get pv "$(kubectl -n studio-dev get pvc <claim> -o jsonpath='{.spec.volumeName}')" -o jsonpath='{.spec.hostPath.path}{.spec.local.path}'` |
| `dev.runners` | For each role and slot: `kubectl -n studio-dev exec deploy/runner-<role> -c runner -- grep -E '^RUNNER_(ID\|SERVER_URL)=' /var/lib/agent-host/<role>/slots/<slot>/installation.env`; `RUNNER_ID` is `runnerId`, `RUNNER_SERVER_URL` is `enrolledAt` |
| `prod.origin` | The PROD origin |
| `prod.statePaths` | The PROD Studio data folder (`STUDIO_DATA_DIR` of its Compose stack) and the state folders of PROD's KORI runners |
| `prod.runnerIds` | PROD **Settings > Access > Runners**, or the `RUNNER_ID` of PROD's runner env files |
| `probes.devRunnersAtProd` | For each DEV slot: `kubectl -n studio-dev exec deploy/runner-<role> -c runner -- sh -c 'curl -s -o /dev/null -w "%{http_code}\n" -H "Authorization: Bearer $(cat /var/lib/agent-host/<role>/slots/<slot>/runner.token)" https://<PROD origin>/api/auth/runner'`. The route only names the caller's runner identity; it claims nothing. |
| `probes.devDeployerPushToProd` | `rejected` when GitHub refused the scratch push of the DEV deploy key to `clusters/prod/` ([DEV and PROD identities, section 2, step 7](../setup/dev-prod-identities.md#2-environment-repository-and-registry-owner)), else `accepted` |

The checks:

| Check | Passes when |
|---|---|
| `installation-identity` | DEV has an HTTPS origin equal to the DEV origin of the matrix and apart from PROD, runs in `studio-dev`, and Flux applied a released record. |
| `distinct-state` | `studio-data` and `runner-state` share no path with a PROD state folder, in either direction. |
| `enrollments` | Each role has slots `a` and `b` with distinct enrolled `runner_` identities, all enrolled at the DEV origin, none known to PROD. |
| `prod-work` | The matrix passes its dry run and lets no DEV identity claim `work:prod`, and PROD answered 401 or 403 to every DEV runner credential. |
| `clusters-prod` | The matrix lets `studio-dev-deployer` write `clusters/dev/` and not `clusters/prod/`, and the scratch push to `clusters/prod/` was rejected. |

A failed check names the identity, path or probe. Fix the cause, collect the
field again and rerun the check; do not hand DEV to AGT-5034 before it
passes.

## Worker rollout

A deploy that changes the runner digest rolls each runner Deployment
(maxSurge 1, maxUnavailable 0; AGT-4893 S4 applied to pods):

1. The image transformer writes the new digest into the container image and
   into the pod annotation `agent-studio/runner-image`; the new pod reads the
   annotation as `RUNNER_POD_RELEASE_IMAGE`.
2. The new pod takes the slot the old pod does not hold and starts with claim
   admission closed: its daemon does not start yet.
3. It acknowledges the exact release: the image is pinned by digest, the
   runner reports that image with the commit and version built into it, and
   the DEV control plane answers the same release version. It then writes
   `release-acknowledged.json` in its slot, `agent-host pod-ready` passes, and
   the daemon starts claiming.
4. The Deployment now stops the old pod. Its preStop hook
   `agent-host pod-drain` closes its claim admission and waits until its
   running attempts settle under the leases they hold (bounded by
   `RUNNER_DRAIN_TIMEOUT_SECONDS`: 1 hour for coding, 2 hours for review,
   within the termination grace period). The daemon stops itself when
   drained and frees the slot for the next rollout.

| Observation | Meaning and action |
|---|---|
| New pod unready, log `pod admission closed: the control plane runs X and this pod runs Y` | The API of the release is not up yet. It clears when the API starts; if not, check `kubectl -n studio-dev rollout status deployment/api`. |
| New pod exits, log `pod release refused: ...` | The pod does not run the declared release (unpinned image, other image, unversioned build). The Deployment keeps the old pod; after `progressDeadlineSeconds` (30 minutes) Flux reports the deploy as failed. Deploy a correct release or roll back. |
| New pod waits, log `no free runner slot (a (held by ...), b (held by ...))` | Two older pods still settle. The pod opens when one finishes. A slot whose owner record is older than 5 minutes is taken over, and its persisted attempts are adopted under the same identity. |
| `FailedCreate` with `exceeded quota` on a runner ReplicaSet | A second rollout started while an old pod still drains. Kubernetes creates the pod once that pod ends. |
| preStop reports `drain timed out` | The attempt outlived the bound. Kubernetes then stops the pod; the control plane recovers its lease when it expires. |

## Rollback

`write-env` prints the deploy commit. Revert it in the environment
repository and push it with the `studio-dev-deployer` key:

```sh
git -C env-repo revert --no-edit <deploy commit>
GIT_SSH_COMMAND="ssh -i <path of the studio-dev-deployer key> -o IdentitiesOnly=yes" git -C env-repo push
```

Flux applies the previous release record; the runner roles roll back with
the same protocol. The serving-generation rules of the
[k3s runbook](../setup/k3s-install.md#rollback) apply to the API.

## Known limits

- DEV runs the networked monolith API, which does not offer
  `live-probe-admission-v1`. The DEV live-probe cap of AGT-5031 applies once
  DEV runners connect to a standalone Task Server; until then the DEV
  provider accounts' own limits bound live probes.
- The runner pods reach the DEV control plane through the ingress; a cluster
  without hairpin access to its own ingress address needs the CoreDNS entry
  of step 2 to point at an address the pods can reach.
