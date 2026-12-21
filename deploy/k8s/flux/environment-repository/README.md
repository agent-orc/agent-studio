# Studio environment repository

Template of the private repository from which Flux deploys the Studio
(AGT-5030). Copy it into an empty private repository; the operator then
bootstraps Flux with `--path=clusters/dev` (and, for PROD, `clusters/prod`).
Steps: [k3s installation runbook](https://github.com/agent-orc/agent-studio/blob/main/docs/operations/setup/k3s-install.md).

```
clusters/
  dev/
    kustomization.yaml        root of the DEV cluster folder
    flux-system/              written by flux bootstrap
    studio/
      studio.yaml             GitRepository and Kustomization studio-dev
      kustomization.yaml      copies release.env into studio.yaml
      release.env             the release of DEV: id, commit, image digests
  prod/                       the same for PROD (studio-prod)
```

A deploy is one commit that changes `clusters/<env>/studio/release.env`,
written by `deploy/k8s/release_images.py environment` of the Studio
repository; for DEV, `deploy/k8s/scripts/write-env` writes and commits it as
the DEV deploy identity. A rollback reverts that commit. Flux applies the Studio package of
the recorded commit with the recorded digests, as the namespace-scoped
ServiceAccount `studio-<env>-applier`.

The [continuous DEV delivery controller](../../../../docs/operations/agt-dev/continuous-delivery.md)
uses this same switch path with an expected environment head. The bootstrap
Kustomization applies the environment commit. The product Kustomization
`studio-dev` applies the pinned product SHA and digest set. Both current
Ready revisions are recorded before convergence passes.

## Infrastructure proposals

Platform may propose changes under `clusters/<env>/infrastructure/` through
Studio. Proposals under `clusters/<env>/apps/<application>/` or
`clusters/<env>/studio/` require an Owner decision on the exact change before
submission. The operator controls which proposals become commits and which
paths Flux reconciles.

## Who may write what

| Path | Writer |
|---|---|
| `clusters/dev/studio/release.env` | The DEV deploy identity. |
| `clusters/prod/studio/release.env` | Only an approved promotion: the Release manager proposes the release after the 24-hour DEV soak and confirms it (owner decisions E1 and E2). The owner sees every promotion and can hold or override it. |
| Everything else, including `clusters/*/kustomization.yaml`, `clusters/*/flux-system/` and `clusters/*/studio/studio.yaml` | The operator. Flux reconciles these files with its own cluster-wide rights, so no deploy identity may change them. |

Enforce the table with the repository's rules: a branch ruleset that limits
each deploy identity to its `release.env` path, and code owners for the
operator paths. The DEV and PROD deploy identities are separate (AGT-5031);
the cluster itself only reads this repository.
