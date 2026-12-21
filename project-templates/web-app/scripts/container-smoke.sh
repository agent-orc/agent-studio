#!/bin/sh
set -eu

cd "$(dirname "$0")/.."
project="web-app-smoke-$(node -e 'process.stdout.write(require("node:crypto").randomBytes(8).toString("hex"))')"
directory=$(mktemp -d)
export DATABASE_URL_SECRET_FILE="$directory/connection"
export DATABASE_PASSWORD_SECRET_FILE="$directory/password"
cleanup() {
  status=$?
  docker compose -p "$project" -f deploy/compose.yml down --volumes || status=1
  rm -rf "$directory" || status=1
  exit "$status"
}
trap cleanup EXIT
node -e '
  const fs = require("node:fs");
  const password = require("node:crypto").randomBytes(32).toString("base64url");
  fs.writeFileSync(process.env.DATABASE_PASSWORD_SECRET_FILE, password, {mode: 0o444});
  fs.writeFileSync(process.env.DATABASE_URL_SECRET_FILE, "postgresql://app:" + password + "@database:5432/app", {mode: 0o444});
'
docker compose -p "$project" -f deploy/compose.yml up --build --wait --wait-timeout 120
docker compose -p "$project" -f deploy/compose.yml exec -T app node -e '
  fetch("http://127.0.0.1:3000/readyz").then(async response => {
    console.log("Readiness:", response.status, await response.text());
    if (!response.ok) process.exitCode = 1;
  }).catch(() => { process.exitCode = 1; });
'
