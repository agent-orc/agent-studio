# Studio package for Kubernetes (k3s)

Kustomize manifests of the networked Studio stack for a k3s installation
(AGT-5030). The operator steps, the GitOps deploy and rollback flow and the
services left out of the cluster are in
[docs/operations/setup/k3s-install.md](../../docs/operations/setup/k3s-install.md).

| Path | Content |
|---|---|
| [`base/`](base/kustomization.yaml) | One workload per Compose service, Services, Ingress, PersistentVolumeClaim, ConfigMaps, Secret references, NetworkPolicies, ServiceAccount and Role. Images by digest only. |
| [`overlays/dev/`](overlays/dev/kustomization.yaml), [`overlays/prod/`](overlays/prod/kustomization.yaml) | Namespace, hostname, ingress, storage and runtime class, replicas and resources. DEV adds the 8-core, 16 GiB ResourceQuota and one coding and one review slot. |
| [`cluster/`](cluster/dev/kustomization.yaml) | Namespaces and the namespace-scoped Flux applier identity, applied once by the operator. |
| [`flux/environment-repository/`](flux/environment-repository/README.md) | Template of the private environment repository with `clusters/dev/` and `clusters/prod/`. |
| [`release-images.json`](release-images.json), [`release-images.md`](release-images.md), [`release_images.py`](release_images.py) | Release image digests, their format, and the tool that records them and writes a deploy. |
| [`tests/`](tests/k8s-package.test.sh) | Render and schema checks. |

## Checks

```sh
bash deploy/k8s/tests/k8s-package.test.sh
```

The test downloads the pinned `kustomize`, `kubeconform` and `yq` (checksums
in [`tests/tools.sh`](tests/tools.sh)) into `~/.cache/agent-studio/k8s-tools`,
renders both overlays, the cluster setup and the environment template,
validates them against the Kubernetes 1.37 and Flux schemas at pinned
commits, and asserts that every image is referenced by digest. It needs
`python3`, `curl` and network access, and no YAML package. The command is the
`k8s-package` test suite of [`.agent-studio/project.yml`](../../.agent-studio/project.yml),
a declared test command. `deploy/k8s/` lies outside every mapped source
folder, so the review of a change there keeps the full declared test plan and
runs it; `merge-window-checks.json` also runs it first after a merge that
touches `deploy/k8s/`.
