# release-images.json

The digests of the images one Studio release built once and tagged with its
release id `v<version>`. The release workflow writes the file with
`release_images.py record` after the images are promoted and attaches it to the
GitHub release. A deploy reads it with `release_images.py environment`
([deploy flow](../../docs/operations/setup/k3s-install.md#deploy)).

```json
{
  "schemaVersion": 1,
  "release": "v0.9.6",
  "commit": "<full 40-character commit SHA of the release>",
  "images": {
    "api": { "repository": "ghcr.io/agent-orc/agent-studio-api", "digest": "sha256:<64 hex>" },
    "web": { "repository": "ghcr.io/agent-orc/agent-studio-web", "digest": "sha256:<64 hex>" },
    "operations-server": { "repository": "ghcr.io/agent-orc/agent-operations-server", "digest": "sha256:<64 hex>" },
    "operations-agent": { "repository": "ghcr.io/agent-orc/agent-operations-agent", "digest": "sha256:<64 hex>" }
  }
}
```

| Field | Rule |
|---|---|
| `schemaVersion` | `1`. |
| `release` | Release id `v<major>.<minor>.<patch>`, or `unreleased` for the checked-in record. |
| `commit` | Full lowercase commit SHA of the release; `null` only when unreleased. |
| `images` | Exactly the four images of the networked stack that the release builds: API (`backend/Dockerfile`), web (`frontend/Dockerfile`), Operations Server and Operations Agent. The Compose edge image (Caddy) is not a release image; the cluster's ingress controller replaces it. |
| `images.<key>.repository` | The fixed repository of that image; the manifests use the same names. |
| `images.<key>.digest` | `sha256:` and 64 lowercase hex characters. |

The checked-in file is the `unreleased` record: every digest is the all-zero
`sha256:000…`, and the manifests in `base/` carry the same digests. No registry
serves that digest, so a deploy that misses the release digests fails at image
pull instead of running another image. `release_images.py check --released`
and `release_images.py environment` refuse the unreleased record, and the
package test keeps the manifests equal to this file.
