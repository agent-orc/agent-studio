#!/usr/bin/env bash
# Checks of the Studio k8s package (AGT-5030): the release image record tool,
# then both overlays, the cluster setup and the environment repository template
# rendered with the pinned kustomize and validated with the pinned kubeconform.
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
python3 -c 'import yaml' 2>/dev/null || {
  echo 'The k8s package checks need PyYAML (Debian and Ubuntu: python3-yaml).' >&2
  exit 2
}
K8S_TOOLS="$(bash "$here/tools.sh")"
export K8S_TOOLS
python3 -I "$here/test_release_images.py"
python3 -I "$here/test_k8s_package.py"
