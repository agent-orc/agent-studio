#!/usr/bin/env bash
# Pinned tools of the k8s package checks (AGT-5030). Prints the directory that
# holds kustomize, kubeconform and yq. Downloads each file once into the cache,
# verifies its SHA-256 and refuses a mismatch. yq turns YAML into JSON for the
# Python checks, so they need no YAML package on the host.
set -euo pipefail

KUSTOMIZE_VERSION=v5.8.3
KUBECONFORM_VERSION=v0.8.0
YQ_VERSION=v4.55.1
declare -A SHA256=(
  [kustomize_linux_amd64]=cb9e31198d3f63b44848bd0afc4c8efc56e6cfef9c93a4a39a211940e6decd61
  [kustomize_linux_arm64]=9867b76482cfc6d25b546abc1d2b5a32bd137505aba640649b4b378f64f6d68f
  [kubeconform_linux_amd64]=9bc2bffbf71f261128533edaf912153948b7ff238f9a531ae6d34466ec287883
  [kubeconform_linux_arm64]=1f53fc8e81258197a35e8603054162a5af1de8c5af13746c71ab680d9534ed87
  [yq_linux_amd64]=6e92be74575f4a03255b0aff9f7fcba37071a26c955387d4f62ca21ed4e190e9
  [yq_linux_arm64]=69d0349df0e6b6bcedc7261d4672c09169505fbbbce277e4a20dcec8ee7580e9
)

case "$(uname -s)-$(uname -m)" in
  Linux-x86_64) arch=amd64 ;;
  Linux-aarch64|Linux-arm64) arch=arm64 ;;
  *) echo "k8s package checks support Linux amd64 and arm64 only." >&2; exit 2 ;;
esac

cache="${K8S_TOOLS_DIR:-${XDG_CACHE_HOME:-$HOME/.cache}/agent-studio/k8s-tools}/kustomize-$KUSTOMIZE_VERSION-kubeconform-$KUBECONFORM_VERSION-yq-$YQ_VERSION-$arch"
mkdir -p "$cache"

# fetch <name> <url> <sha256> [raw]: a tar.gz holding <name>, or with raw the binary itself.
fetch() {
  local name="$1" url="$2" expected="$3" format="${4:-tar}"
  [[ -x "$cache/$name" ]] && return 0
  local scratch
  scratch="$(mktemp -d)"
  trap 'rm -rf -- "$scratch"' RETURN
  curl --fail --silent --show-error --location --retry 3 --output "$scratch/download" "$url"
  local actual
  actual="$(sha256sum "$scratch/download" | cut -d' ' -f1)"
  if [[ "$actual" != "$expected" ]]; then
    echo "Checksum mismatch for $url: expected $expected, got $actual." >&2
    return 1
  fi
  if [[ "$format" == raw ]]; then
    install -m 0755 "$scratch/download" "$cache/$name"
  else
    tar -xzf "$scratch/download" -C "$scratch" "$name"
    install -m 0755 "$scratch/$name" "$cache/$name"
  fi
}

fetch kustomize \
  "https://github.com/kubernetes-sigs/kustomize/releases/download/kustomize%2F$KUSTOMIZE_VERSION/kustomize_${KUSTOMIZE_VERSION}_linux_$arch.tar.gz" \
  "${SHA256[kustomize_linux_$arch]}"
fetch kubeconform \
  "https://github.com/yannh/kubeconform/releases/download/$KUBECONFORM_VERSION/kubeconform-linux-$arch.tar.gz" \
  "${SHA256[kubeconform_linux_$arch]}"
fetch yq \
  "https://github.com/mikefarah/yq/releases/download/$YQ_VERSION/yq_linux_$arch" \
  "${SHA256[yq_linux_$arch]}" raw
printf '%s\n' "$cache"
