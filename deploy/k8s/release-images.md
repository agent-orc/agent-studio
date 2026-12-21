# release-images.json

The digests of the images one Studio release built once and tagged with its
release id `v<version>`. A step of the release workflow writes the file after
the images are promoted and attaches it to the GitHub release. A deploy reads it
with `release_images.py environment`
([deploy flow](../../docs/operations/setup/k3s-install.md#deploy)); for DEV,
`scripts/publish-images` verifies the published digests against it and
`scripts/write-env` commits it ([DEV install](../../docs/operations/agt-dev/install.md)).

Agents may not change `.github/workflows/`, so the owner applies that release
workflow step from the patch handed over with AGT-5030. The step calls the two
commands of this folder:

```sh
python3 deploy/k8s/release_images.py record --release v<version> \
  --commit <release commit SHA> --output release-images.json
python3 deploy/k8s/release_images.py check --released release-images.json
```

`record` resolves the digest of each release image tagged `v<version>` with
`regctl image digest`; `check --released` refuses a malformed or unreleased
record before the file is attached. The same commands can be run by hand for a
release made before the patch is applied. A record written before AGT-5033
names four images and is refused; run `record` again for that release, whose
`agent-host` image the release workflow already published.

```json
{
  "schemaVersion": 1,
  "release": "v0.9.6",
  "commit": "<full 40-character commit SHA of the release>",
  "images": {
    "api": { "repository": "ghcr.io/agent-orc/agent-studio-api", "digest": "sha256:<64 hex>" },
    "web": { "repository": "ghcr.io/agent-orc/agent-studio-web", "digest": "sha256:<64 hex>" },
    "operations-server": { "repository": "ghcr.io/agent-orc/agent-operations-server", "digest": "sha256:<64 hex>" },
    "operations-agent": { "repository": "ghcr.io/agent-orc/agent-operations-agent", "digest": "sha256:<64 hex>" },
    "runner": { "repository": "ghcr.io/agent-orc/agent-host", "digest": "sha256:<64 hex>" }
  }
}
```

| Field | Rule |
|---|---|
| `schemaVersion` | `1`. |
| `release` | Release id `v<major>.<minor>.<patch>`, exact-SHA DEV candidate `v<major>.<minor>.<patch>-dev.sha<full commit SHA>`, or `unreleased` for the checked-in record. A DEV candidate suffix must equal `commit`. |
| `commit` | Full lowercase commit SHA of the release; `null` only when unreleased. |
| `images` | Exactly the five images that the release builds and a cluster runs: API (`backend/Dockerfile`), web (`frontend/Dockerfile`), Operations Server, Operations Agent of the networked stack, and the runner `agent-host` (`runner/Dockerfile`) of the DEV runner roles (AGT-5033; on k3s a worker release is this image by digest). The Compose edge image (Caddy) is not a release image; the cluster's ingress controller replaces it. |
| `images.<key>.repository` | The fixed repository of that image; the manifests use the same names. |
| `images.<key>.digest` | `sha256:` and 64 lowercase hex characters. |

The checked-in file is the `unreleased` record: every digest is the all-zero
`sha256:000…`, and the manifests in `base/` and the runner roles of
`overlays/dev/` carry the same digests. No registry
serves that digest, so a deploy that misses the release digests fails at image
pull instead of running another image. `release_images.py check --released`
and `release_images.py environment` refuse the unreleased record, and the
package test keeps the manifests equal to this file.

The continuous DEV controller (AGT-5035) builds the five images directly from
a durable green develop SHA, reserving its unique DEV candidate release tag,
and writes the same version-1 record with the exact source commit. Its
immutable candidate manifest also records source, recipe and artifact
digests. See the [continuous DEV delivery contract](../../docs/operations/agt-dev/continuous-delivery.md).
Existing tagged release records retain their original format.
