# Continuous DEV delivery

AGT-5035 implements AGT-4893 slice S7, decisions E2, E3, D4 and D5. An operator
installs the DEV delivery controller on a trusted Linux build and delivery
host. It uses the project-read post-merge API, a read-only product Git
checkout, the release image builder, the DEV deploy key and namespace-scoped
read observations from KORI. Flux alone applies the package. PROD promotion
is a separate authority (AGT-5036).

## Installation

Complete the [KORI installation](install.md) and
[identity setup](../setup/dev-prod-identities.md) first. Use a single private,
persistent journal directory across three independent controller timers.
Back up its contents with the environment repository. Use a full product
checkout with a read-only origin and the complete develop and release
history, including the currently installed DEV commit. The controller
fetches only develop and builds in a disposable local clone of that
checkout. It never writes product refs on the origin.

Install a pinned copy of the Studio tooling in
`/opt/studio-dev-delivery`, Python 3.11 or newer, Node, Git, regctl,
Docker with buildx, and kubectl. Give the service user
`studio-dev-delivery` a dedicated build daemon (for example rootless Docker).
The host and credentials belong to the operator. Restrict writes to the
tooling and configuration to the operator, and limit the service user to the
journal, source checkout and its own credentials. Use the existing registry
identity `studio-release-builder` and reserve immutable tags of the form
`vX.Y.Z-dev.sha<FULL_SHA>` for this single builder. Permit tag/digest and
image-config verification for this identity using the same registry as
`publish-images`. Set `STUDIO_REGISTRY_USER` when required by the registry account. Both build retries and normal release publication must
respect these reserved tags.

Use a token with project read and workspace read access for the installation that owns Studio's integration
receipts. The configured project must be its exact display name. Its token
stays on this trusted host and is used only for the configured HTTPS origin.
The DEV API token is separate, restricted to operator-authorized DEV reads of
health, version and runtime reader inventory. Supply the Kubernetes context
for KORI as the observer service account. The operator applies its roles:

```sh
kubectl --context kori apply -f deploy/k8s/controller/observer.yaml
kubectl --context kori auth can-i get kustomizations.kustomize.toolkit.fluxcd.io/studio-dev \
  -n flux-system --as system:serviceaccount:flux-system:studio-dev-delivery-observer
kubectl --context kori auth can-i list pods -n studio-dev \
  --as system:serviceaccount:flux-system:studio-dev-delivery-observer
kubectl --context kori auth can-i patch deployments -n studio-dev \
  --as system:serviceaccount:flux-system:studio-dev-delivery-observer
kubectl --context kori auth can-i list pods -n studio-prod \
  --as system:serviceaccount:flux-system:studio-dev-delivery-observer
```

The first two permission checks return yes, and the last two return no. The
read roles allow the bootstrap Kustomization `flux-system`, the product
Kustomization and GitRepository `studio-dev`, and DEV pod listing. Provision a
renewable, short-lived observer credential in an operator-managed kubeconfig
with context `kori`. The service account has no automatic token mount,
secret reads, workload writes, exec access or PROD grants.

Create `/etc/studio-dev-delivery/config.json` with installation values.
This example uses the standard Flux bootstrap name and SSH environment
repository URL. Replace the example integration URL, project name, product
origin, environment repository, and bootstrap commit with their actual values.
The bootstrap commit must be the full source SHA currently selected in
DEV's released `release.env`.

```json
{
  "environment": "dev",
  "integrationOrigin": "https://studio.example.internal",
  "integrationProject": "Agent Studio",
  "integrationTokenFile": "/etc/studio-dev-delivery/integration-read.token",
  "sourceRepository": "/var/lib/studio-dev-delivery/source",
  "sourceUrl": "https://github.com/agent-orc/agent-studio.git",
  "environmentRepository": "git@github.com:example-dev/studio-environments.git",
  "environmentBranch": "main",
  "bootstrapCommit": "<full installed source SHA>",
  "fluxProductUrl": "https://github.com/agent-orc/agent-studio.git",
  "fluxRoot": "flux-system",
  "kubeContext": "kori",
  "devTokenFile": "/etc/studio-dev-delivery/dev-read.token",
  "artifactIdentitiesFile": "/etc/studio-dev-delivery/artifact-identities.json",
  "platform": "linux/amd64",
  "convergenceTimeoutSeconds": 1200
}
```

Use the current released dependency provenance for CodingAgentRunner and
coding-agent-chat in `artifact-identities.json`. Its `car` and `cac` objects are indexed by exact locked version.
Each version entry carries `version`, `tag`, `commit` and `integrity`, using the actual
immutable registry release facts described in the
[build manifest contract](../stable-release-contract.md). Maintain this
operator-owned file when a dependency release changes, retaining prior version entries. The existing
`generate-build-manifest.mjs` validates the version and integrity against the
candidate's source lockfiles before a build. A missing or mismatched
dependency fact holds that candidate's build and preserves its journal. The
file shape is:

```json
{
  "car": {
    "0.8.0": {
      "version": "0.8.0",
      "tag": "v0.8.0",
      "commit": "<verified CodingAgentRunner release SHA>",
      "integrity": "<verified NuGet release integrity>"
    }
  },
  "cac": {
    "0.5.1": {
      "version": "0.5.1",
      "tag": "v0.5.1",
      "commit": "<verified coding-agent-chat release SHA>",
      "integrity": "<verified npm release integrity>"
    }
  }
}
```


The three systemd instances share the above config and private state. Set
`STUDIO_REGISTRY_TOKEN_FILE` in
`/etc/studio-dev-delivery/build.env`, and
`STUDIO_ENV_REPO_KEY_FILE` and `KUBECONFIG` in
`/etc/studio-dev-delivery/deliver.env`. If needed, set the dedicated Docker
socket in `build.env`. The token and key files must be mode 0600, owned by
the service user and outside the checkout. The product read credentials
are independent of these credentials. Configure SSH known hosts and
non-interactive product Git access before activation.

After provisioning the service account, private files and configured source
checkout, the operator installs and enables the supplied host units:

```sh
sudo install -m 0644 deploy/k8s/controller/dev-delivery@.service /etc/systemd/system/
sudo install -m 0644 deploy/k8s/controller/dev-delivery@.timer /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now dev-delivery@collect.timer dev-delivery@build.timer dev-delivery@deliver.timer
```

Each timer runs after its previous invocation finishes. Each worker also
holds an exclusive process lease in the journal. Build publication and
collection continue during a switch, a convergence wait, an operator hold or
a booked soak. Keep one controller installation per DEV environment and use
the same persistent journal when upgrading the tooling. The binding file
refuses a change of installation, source repository, deploy target, initial
commit or platform. Architecture changes to that binding require an
operator-controlled migration of the journal.

## Eligibility and candidate contract

The collection worker reads the durable
[`GET /api/projects/{project}/post-merge-runs` summaries and
`GET /api/develop-states`](../../system/contracts/post-merge-api.md#develop-disposition)
between two direct fetches of remote develop. A green terminal receipt at
the exact fetched tip, green develop disposition, no line stop and matching
last-green SHA permit automatic delivery. Running, red, inconclusive,
skipped, stale-tip and inaccessible evidence grant no switch. A push alone
grants no eligibility. The switch worker rechecks these facts immediately
before requesting the environment commit.

On activation the collector records the current observed history as its
baseline and admits the exact current green tip when it differs from the installed bootstrap SHA. Subsequent polls collect
new green terminal receipts on the durable develop ancestor line, even if
the tip has advanced since the last poll. These receipts can stage immutable
candidates, while only a current exact green authorizes a switch. Latest
terminal evidence for a SHA wins over older evidence. Each observed SHA has
one wave intent. The retained post-merge history is bounded at 512 receipts.
The collection journal reports retention gaps if the controller was offline
past that window, so missing waves are visible.

The build worker selects one unbuilt wave, with a five-minute backoff on a
failed build so later waves remain buildable. It records source SHA-256 of
the exact Git archive, a recipe and its SHA-256, the dependency build
manifest, and all five registry image digests. The candidate artifact digest
is SHA-256 of the canonical release-image JSON. Canonical JSON uses sorted
keys, compact separators and UTF-8. Each image tag identifies exactly one
wave and carries its source and recipe labels. On retry the builder
validates existing registry digests and labels and continues with only
missing images. A moved or missing previously recorded tag, mismatched
recipe, or invalid dependency manifest holds the build. The five-image
record and immutable candidate are written after every image has been
verified. Failed steps are visible in `build.json`.

```text
journal/
  binding.json
  collection.json
  waves/<source SHA>/
    wave.json
    build.json
    build-manifest.json
    release-images.json
    candidate.json
  delivery.json
  qualifications/<journal digest>.json
```

The `candidate.json` fields are `schemaVersion: 1`, `wave` (source commit,
run ID, kind, start and collection times, observed develop SHA), `sourceSha256`,
`recipe`, `recipeSha256`, `artifactSha256`, `buildStartedAt`, `availableAt`,
and `release` in the [release image format](../../../deploy/k8s/release-images.md).
The source SHA, recipe and artifact digests remain the same for every replay
of a completed candidate.

## Switch, receipts and recovery

Use a fresh private clone of the environment repository for each switch
attempt. The controller journals the intent and before-image, checks the
authority schema in both exact sources, and invokes `write-env --env dev
--expected-head <recorded remote head>`. The DEV identity writes only
`clusters/dev/studio/release.env`. The script requires the recorded head
after its fast-forward pull. The controller confirms the remote commit, its
parent, author, sole changed path and exact release content through a fresh
clone before publishing a passing switch receipt. A refused push, a lost
response or a crash leaves the intended switch recoverable from the remote.
An unrelated environment commit can advance an unpublished intent only when
the DEV release file and its history are unchanged. The push uses the
expected head as a compare-and-swap lease. A conflicting DEV release change
holds the intent visibly. Reserve the environment branch for the switch and
convergence interval so Flux can observe the exact switch commit.

The root Flux Kustomization reports the environment repository revision.
`studio-dev` reports the pinned *product* source revision. The controller
requires both exact revisions, current-generation Ready conditions,
`studio-dev` health checking, the release annotation, the pinned GitRepository
source and the exact five digest mappings. The switch and convergence receipts
record the same environment commit and include the actual product revision.
The persisted deadline limits convergence attempts. A missed deadline holds
delivery, preserves the switch commit, and prevents another switch. An
operator may retry convergence on that same commit or revert it.

The controller records the [release receipt format](receipts.md#observation-and-receipt-format)
in `delivery.json`, with the exact source SHA and digest set for each
deployment. Queue seconds measure collection to build start. Build seconds
measure build start to verified artifact availability, including retry time.
Availability seconds measure artifact availability to confirmed remote switch.
Convergence seconds measure confirmed switch to observed Flux health. The
automatic non-billable canary reads DEV health, exact API version and all
pinned pod image identities. Smoke state changes are retained with the deployment. The provider canary receipt is held until the
capped, staffed W4 rehearsal evidence is available. The retirement receipt
passes when the live pods and runtime readers all resolve to the candidate.
Missing evidence holds the affected receipt. The controller consumes the
existing W1 to W4 qualification and provider canary receipts from the
operator-run [DEV rehearsal](receipts.md); it does not spend provider quota
or run offline PROD-shaped preflight. It retains the full imported journal
and checks its release, predecessor, receipt identity and timestamps. The
qualification journal also carries the isolation, injection and preflight
evidence for the future PROD gate.

For interactive administration on the controller host, use the same service
user, with the appropriate owner-only environment variables for the action.
For actions that read or write the environment repository, load the simple
shell assignments from `deliver.env` under that user:

```sh
set -a
. /etc/studio-dev-delivery/deliver.env
set +a
delivery=/opt/studio-dev-delivery/deploy/k8s/scripts/dev-delivery
config=/etc/studio-dev-delivery/config.json
journal=/var/lib/studio-dev-delivery/journal
dev_delivery() {
  "$delivery" --config "$config" --journal "$journal" "$@"
}
dev_delivery status
dev_delivery pin
dev_delivery hold
dev_delivery resume
dev_delivery retry
dev_delivery rollback
```

These are individual operations. `status` lists the durable current
release, pending deployment, build states, receipts and explicit supersession
records. `pin` books the live settled release for exactly 24 hours, without
stopping collection or construction. After expiry the next current eligible
built descendant delivers automatically. Only after a newer descendant
converges does the journal mark an undelivered ancestor wave superseded.
Previously delivered waves retain their delivery history. A pin is a
reservation of the release, separate from the qualification verdict.

Use `hold` before a staffed rehearsal to pause creation of new switch
intents. Outstanding switches reconcile. Seed W2 on the predecessor with the
prepared candidate's `release-images.json`, resume delivery, and book the
soak once the candidate converges. Complete the existing rehearsal procedure.
Import its finished journal while that candidate remains live:

```sh
dev_delivery qualify --qualification /absolute/path/to/rehearsal/journal.json
```

The controller appends the measured workload, canary and retirement receipts
once, preserving earlier holds and the digest set. The returned status
contains the qualification journal digest. `retry` requests another bounded
convergence interval after a deadline, or reconciles a pending publication
against the remote. `rollback` writes a new DEV commit that reverts the
confirmed switch, validates the exact predecessor and records the revert
commit and its convergence receipts. A source schema downgrade is refused
before publication; use the documented DEV backup/restore procedure for
that recovery. Rollback cancels a pin and holds new switches until
`resume`. A reverted SHA is never automatically redeployed by duplicate
evidence. The next eligible descendant can deliver after resume.

If a remote commit is unexpectedly advanced, inspect the pending intent,
remote history and the exact release file before recovery. Never rewrite a
journal to make a receipt pass. Retain the environment repository history
and controller journal when escalating an ambiguous publication to the
operator.

## Verification

Run the focused replay independently of KORI:

```sh
python3 -I deploy/k8s/tests/test_dev_delivery.py
bash deploy/k8s/tests/k8s-package.test.sh
```

The replay uses disposable product and environment Git repositories, actual
`write-env` and revert commits, fake registry responses and Flux/DEV
observations. It checks red, stale and duplicate evidence, recovered green
waves between polls, image publication retry, an exact warm green switch,
pin/backlog recovery, convergence deadline and retry, lost push reply,
bound canary receipts and rollback. KORI installation, real registry
publication, provider usage and live Flux observations require the operator's
installed credentials and staffed rehearsal. The observer schema and
permissions are checked by the package test.
