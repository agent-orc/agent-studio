#!/bin/sh
set -eu
[ "${1:-}" = get ] || exit 0
protocol= host= path=
while IFS='=' read -r key value; do
  [ -n "$key" ] || break
  case "$key" in
    protocol) protocol="$value" ;;
    host) host="$value" ;;
    path) path="$value" ;;
  esac
done
[ "$protocol://$host/$path" = "$AGENT_REPOSITORY_SOURCE" ] || exit 0
[ -r /run/agent-secrets/github-token ] || exit 0
printf 'username=x-access-token\npassword='
cat /run/agent-secrets/github-token
printf '\n'
