#!/usr/bin/env bash
# Checks of the Studio k8s package (AGT-5030): the release image record tool,
# then both overlays, the cluster setup and the environment repository template
# rendered with the pinned kustomize and validated with the pinned kubeconform,
# then the DEV install scripts publish-images, write-env and
# check-dev-isolation (AGT-5033; they also need git and node).
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
K8S_TOOLS="$(bash "$here/tools.sh")"
export K8S_TOOLS
python3 -I "$here/test_release_images.py"
python3 -I "$here/test_k8s_package.py"
python3 -I "$here/test_dev_scripts.py"
python3 -I "$here/test_dev_rehearsal.py"
python3 -I "$here/test_prod_promotion.py"

python3 -I "$here/test_dev_delivery.py"

python3 -I "$here/test_cutover.py"
