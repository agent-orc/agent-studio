#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
stack="$repo_root/deploy/compose/monolith-networked"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/stack" "$work/data/origin-pull"
cp "$stack"/{compose.yaml,runtime-compatibility.yaml,Caddyfile.public,Caddyfile.cloudflare,Caddyfile.private,Caddyfile.frontend,cloudflare-ips.caddy,check-edge-config.sh,backup-encrypted.sh,restore-to-scratch.sh,monitor-baseline.py} "$work/stack/"
printf 'STUDIO_CADDYFILE=./Caddyfile.cloudflare\nSTUDIO_PUBLIC_CLOUDFLARE_EDGE=true\nSTUDIO_RESTART_POLICY=on-failure\nSTUDIO_DATA_DIR=%s/data\n' "$work" > "$work/stack/.env"
for key in STUDIO_API_DIGEST STUDIO_WEB_DIGEST STUDIO_EDGE_DIGEST; do
  printf '%s=%s\n' "$key" "$(openssl rand -hex 32)" >> "$work/stack/.env"
done
printf 'STUDIO_ACCESS_AUTH_URL=https://access.example.test\nSTUDIO_ACCESS_MFA_ENFORCED=true\n' >> "$work/stack/.env"

make_ca() {
  openssl req -x509 -newkey rsa:2048 -nodes -days 2 \
    -subj "/CN=$1" -keyout "$work/ca.key" \
    -out "$work/data/origin-pull/ca.pem" > /dev/null 2>&1
}

make_ca origin-pull.cloudflare.net
if bash "$work/stack/check-edge-config.sh" "$stack" > "$work/check.log" 2>&1; then
  echo 'Shared Cloudflare origin-pull CA was accepted' >&2
  exit 1
fi
grep -q 'shared origin-pull CA' "$work/check.log"

openssl req -x509 -newkey rsa:2048 -nodes -days 2 \
  -subj '/O=Cloudflare/CN=studio-account-ca' -keyout "$work/ca.key" \
  -out "$work/data/origin-pull/ca.pem" > /dev/null 2>&1
if bash "$work/stack/check-edge-config.sh" "$stack" > "$work/check.log" 2>&1; then
  echo 'Cloudflare organization CA was accepted' >&2
  exit 1
fi
grep -q 'shared origin-pull CA' "$work/check.log"

openssl req -x509 -newkey rsa:2048 -nodes -days 2 \
  -subj '/O=Cloudflare/CN=shared-issuer' -keyout "$work/shared-issuer.key" \
  -out "$work/shared-issuer.pem" > /dev/null 2>&1
openssl req -new -newkey rsa:2048 -nodes \
  -subj '/CN=studio-account-ca' -keyout "$work/account.key" \
  -out "$work/account.csr" > /dev/null 2>&1
openssl x509 -req -in "$work/account.csr" -CA "$work/shared-issuer.pem" \
  -CAkey "$work/shared-issuer.key" -CAcreateserial -days 2 \
  -out "$work/data/origin-pull/ca.pem" > /dev/null 2>&1
if bash "$work/stack/check-edge-config.sh" "$stack" > "$work/check.log" 2>&1; then
  echo 'CA issued by Cloudflare organization was accepted' >&2
  exit 1
fi
grep -q 'shared origin-pull CA' "$work/check.log"

make_ca studio-account-ca
bash "$work/stack/check-edge-config.sh" "$stack" > "$work/check.log" 2>&1
grep -q 'Edge files and origin-pull CA are current.' "$work/check.log"

cp "$work/stack/.env" "$work/valid.env"
sed -i '/^STUDIO_ACCESS_MFA_ENFORCED=/d' "$work/stack/.env"
if bash "$work/stack/check-edge-config.sh" "$stack" > "$work/check.log" 2>&1; then
  echo 'Missing MFA policy attestation was accepted' >&2
  exit 1
fi
grep -q 'STUDIO_ACCESS_MFA_ENFORCED' "$work/check.log"
cp "$work/valid.env" "$work/stack/.env"
sed -i '/^STUDIO_EDGE_DIGEST=/d' "$work/stack/.env"
if bash "$work/stack/check-edge-config.sh" "$stack" > "$work/check.log" 2>&1; then
  echo 'Missing edge image digest was accepted' >&2
  exit 1
fi
grep -q 'STUDIO_EDGE_DIGEST' "$work/check.log"
cp "$work/valid.env" "$work/stack/.env"

cp "$work/data/origin-pull/ca.pem" "$work/account-ca.pem"
make_ca origin-pull.cloudflare.net
cat "$work/account-ca.pem" "$work/data/origin-pull/ca.pem" > "$work/chain.pem"
mv "$work/chain.pem" "$work/data/origin-pull/ca.pem"
if bash "$work/stack/check-edge-config.sh" "$stack" > "$work/check.log" 2>&1; then
  echo 'Origin-pull CA bundle with a shared second certificate was accepted' >&2
  exit 1
fi
grep -q 'exactly one certificate' "$work/check.log"
cp "$work/account-ca.pem" "$work/data/origin-pull/ca.pem"

printf 'STUDIO_PUBLIC_CLOUDFLARE_EDGE=yes\n' >> "$work/stack/.env"
if bash "$work/stack/check-edge-config.sh" "$stack" > "$work/check.log" 2>&1; then
  echo 'Non-boolean public edge flag was accepted' >&2
  exit 1
fi
grep -q 'must be exactly true or false' "$work/check.log"
sed -i '$d' "$work/stack/.env"

if STUDIO_PUBLIC_CLOUDFLARE_EDGE=yes bash "$work/stack/check-edge-config.sh" "$stack" > "$work/check.log" 2>&1; then
  echo 'Exported non-boolean public edge flag was accepted' >&2
  exit 1
fi
grep -q 'must be exactly true or false' "$work/check.log"

printf 'STUDIO_PUBLIC_CLOUDFLARE_EDGE=false\n' >> "$work/stack/.env"
if bash "$work/stack/check-edge-config.sh" "$stack" > "$work/check.log" 2>&1; then
  echo 'Public edge was accepted with a false effective login guard' >&2
  exit 1
fi
grep -q 'STUDIO_PUBLIC_CLOUDFLARE_EDGE=true' "$work/check.log"
sed -i '$d' "$work/stack/.env"

printf 'STUDIO_RESTART_POLICY=unless-stopped\n' >> "$work/stack/.env"
if bash "$work/stack/check-edge-config.sh" "$stack" > "$work/check.log" 2>&1; then
  echo 'Public edge was accepted with Docker restarting containers before the firewall' >&2
  exit 1
fi
grep -q 'STUDIO_RESTART_POLICY=on-failure' "$work/check.log"
sed -i '$d' "$work/stack/.env"

openssl req -x509 -newkey rsa:2048 -nodes -days 1 \
  -subj '/CN=studio.test' -keyout "$work/leaf.key" \
  -out "$work/data/origin-pull/leaf.pem" > /dev/null 2>&1
bash "$work/stack/check-edge-config.sh" "$stack" > "$work/check.log" 2>&1
grep -q 'WARNING: origin-pull leaf certificate expires within 30 days' "$work/check.log"
echo 'Account-specific origin-pull CA and leaf expiry checks passed.'
