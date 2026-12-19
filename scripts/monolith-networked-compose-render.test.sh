#!/usr/bin/env bash
# Renders the networked website stack for each edge mode without starting it:
# setup.sh flags, the Compose model, the adapted Caddy configuration and the
# Cloudflare range update script (AGT-3230). Needs Docker for `compose config`
# and `caddy adapt`; no container stays running.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
stack="$repo_root/deploy/compose/monolith-networked"
caddy_image="${CADDY_IMAGE:-caddy:2-alpine}"
export STUDIO_IMAGE_PREFIX=registry.example/studio
export STUDIO_API_DIGEST="$(openssl rand -hex 32)"
export STUDIO_WEB_DIGEST="$(openssl rand -hex 32)"
export STUDIO_EDGE_DIGEST="$(openssl rand -hex 32)"
export STUDIO_OPERATIONS_SERVER_DIGEST="$(openssl rand -hex 32)"
export STUDIO_OPERATIONS_AGENT_DIGEST="$(openssl rand -hex 32)"
export STUDIO_ACCESS_AUTH_URL=https://access.example.test
export STUDIO_ACCESS_MFA_ENFORCED=true
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# setup.sh hands ownership to UID 10001 through a Docker one-shot when it does
# not run as root. The render needs no ownership change, so stub that call.
mkdir -p "$work/bin"
cat > "$work/bin/docker" <<'STUB'
#!/usr/bin/env bash
exit 0
STUB
chmod +x "$work/bin/docker"

render_setup() {
  local name="$1"
  shift
  mkdir -p "$work/$name"
  cp -a "$stack/." "$work/$name/stack"
  rm -f "$work/$name/stack/.env"
  PATH="$work/bin:$PATH" bash "$work/$name/stack/setup.sh" "$@" 0.0.0-test studio.example.test "$work/$name/data" > /dev/null
  docker compose --project-directory "$work/$name/stack" -f "$work/$name/stack/compose.yaml" \
    --env-file "$work/$name/stack/.env" config --format json > "$work/$name/compose.json"
}

render_setup public
render_setup cloudflare --cloudflare
render_setup direct --cloudflare --allow-direct-origin
render_setup private --private

# Apps use the read-only Unix socket mount and the configured preview host.
STUDIO_APPS_ENABLED=true STUDIO_APPS_DOMAIN=example.test STUDIO_APPS_SOCKET_DIR=/run/studio-apps \
  STUDIO_APPS_UPSTREAM=unix//run/studio-apps/edge.sock Preview__BaseDomain=example.test Preview__HostId=runner_test \
  docker compose --project-directory "$work/cloudflare/stack" -f "$work/cloudflare/stack/compose.yaml" \
    --env-file "$work/cloudflare/stack/.env" config --format json > "$work/apps-compose.json"
python3 - "$work" <<'APPS_COMPOSE'
import json, pathlib, sys
root = pathlib.Path(sys.argv[1])
legacy = json.loads((root / 'cloudflare/compose.json').read_text())['services']
apps = json.loads((root / 'apps-compose.json').read_text())['services']
assert legacy['edge']['environment']['STUDIO_APPS_ENABLED'] == 'false'
assert apps['edge']['environment']['STUDIO_APPS_ENABLED'] == 'true'
assert apps['edge']['environment']['STUDIO_APPS_DOMAIN'] == 'example.test'
assert apps['edge']['environment']['STUDIO_APPS_UPSTREAM'] == 'unix//run/studio-apps/edge.sock'
mount = next(mount for mount in apps['edge']['volumes'] if mount['target'] == '/run/studio-apps')
assert mount['source'] == '/run/studio-apps' and mount['read_only']
assert apps['api']['environment']['Preview__BaseDomain'] == 'example.test'
assert apps['api']['environment']['Preview__HostId'] == 'runner_test'
APPS_COMPOSE

mkdir -p "$work/invalid"
cp -a "$stack/." "$work/invalid/stack"
rm -f "$work/invalid/stack/.env"
if PATH="$work/bin:$PATH" bash "$work/invalid/stack/setup.sh" --allow-direct-origin 0.0.0-test studio.example.test "$work/invalid/data" 2> /dev/null; then
  echo 'setup.sh accepted --allow-direct-origin without --cloudflare' >&2
  exit 1
fi
if [ -e "$work/invalid/stack/.env" ]; then
  echo 'setup.sh wrote .env after rejecting its flags' >&2
  exit 1
fi
if STUDIO_PUBLIC_CLOUDFLARE_EDGE=yes PATH="$work/bin:$PATH" \
  bash "$work/invalid/stack/setup.sh" 0.0.0-test studio.example.test "$work/invalid/data" 2> "$work/invalid-flag.log"; then
  echo 'setup.sh accepted a non-boolean public edge flag' >&2
  exit 1
fi
grep -q 'must be exactly true or false' "$work/invalid-flag.log"
if [ -e "$work/invalid/stack/.env" ]; then
  echo 'setup.sh wrote .env after rejecting the public edge flag' >&2
  exit 1
fi
# A key inside the data directory would travel with every data backup.
if STUDIO_SECRETS_KEY_FILE="$work/invalid/data/keys/secrets.kek" PATH="$work/bin:$PATH" \
  bash "$work/invalid/stack/setup.sh" 0.0.0-test studio.example.test "$work/invalid/data" 2> "$work/invalid-key.log"; then
  echo 'setup.sh accepted a secret store key inside the data directory' >&2
  exit 1
fi
grep -q 'outside the data directory' "$work/invalid-key.log"
if [ -e "$work/invalid/stack/.env" ] || [ -e "$work/invalid/data/keys" ]; then
  echo 'setup.sh wrote state after rejecting the key location' >&2
  exit 1
fi

python3 - "$work" <<'PY'
import base64, json, os, re, sys
work = sys.argv[1]

def model(name):
    with open(os.path.join(work, name, 'compose.json'), encoding='utf-8') as handle:
        return json.load(handle)

def env_file(name):
    values = {}
    with open(os.path.join(work, name, 'stack', '.env'), encoding='utf-8') as handle:
        for line in handle:
            key, _, value = line.rstrip('\n').partition('=')
            values[key] = value
    return values

def mounts(service):
    return {volume['target']: volume['source'] for volume in service['volumes']}

def hardened(name, service):
    assert service['cap_drop'] == ['ALL'], (name, service.get('cap_drop'))
    assert 'no-new-privileges:true' in service['security_opt'], (name, service.get('security_opt'))
    assert int(service['pids_limit']) > 0, (name, service.get('pids_limit'))

expected = {
    'public': ('Caddyfile.public', 'false', 'true', 'on-failure'),
    'cloudflare': ('Caddyfile.cloudflare', 'false', 'true', 'on-failure'),
    'direct': ('Caddyfile.cloudflare', 'true', 'true', 'on-failure'),
    'private': ('Caddyfile.private', 'false', 'false', 'unless-stopped'),
}
for name, (caddyfile, allow_direct, public_edge, restart_policy) in expected.items():
    rendered = model(name)
    env = env_file(name)
    assert env['STUDIO_CADDYFILE'] == './' + caddyfile, (name, env)
    assert env['STUDIO_CLOUDFLARE_ALLOW_DIRECT'] == allow_direct, (name, env)
    assert env['STUDIO_PUBLIC_CLOUDFLARE_EDGE'] == public_edge, (name, env)
    assert env['STUDIO_RESTART_POLICY'] == restart_policy, (name, env)
    edge = rendered['services']['edge']
    assert all(rendered['services'][service]['restart'] == restart_policy
               for service in ('api', 'frontend', 'edge')), (name, rendered['services'])
    edge_mounts = mounts(edge)
    assert edge_mounts['/etc/caddy/Caddyfile'].endswith('/' + caddyfile), (name, edge_mounts)
    assert edge_mounts['/etc/caddy/cloudflare-ips.caddy'].endswith('/cloudflare-ips.caddy'), (name, edge_mounts)
    assert edge_mounts['/etc/caddy/origin-pull'].endswith('/origin-pull'), (name, edge_mounts)
    assert edge['environment']['STUDIO_CLOUDFLARE_ALLOW_DIRECT'] == allow_direct, (name, edge['environment'])
    assert edge['networks']['website']['ipv4_address'] == '172.30.83.2', edge['networks']
    frontend = rendered['services']['frontend']
    assert mounts(frontend)['/etc/caddy/Caddyfile'].endswith('/Caddyfile.frontend'), frontend['volumes']
    assert frontend['networks']['website']['ipv4_address'] == '172.30.83.3', frontend['networks']
    api = rendered['services']['api']
    for service, repository, digest in (
        ('api', 'agent-studio-api', 'STUDIO_API_DIGEST'),
        ('frontend', 'agent-studio-web', 'STUDIO_WEB_DIGEST'),
        ('operations-server', 'agent-operations-server', 'STUDIO_OPERATIONS_SERVER_DIGEST'),
    ):
        assert rendered['services'][service]['image'] == 'registry.example/studio/' + repository + '@sha256:' + env[digest]
        assert rendered['services'][service]['pull_policy'] == 'never'
    key_file = os.path.join(work, name, 'stack', 'keys', 'secrets.kek')
    assert env['STUDIO_SECRETS_KEY_FILE'] == key_file, (name, env)
    assert os.stat(key_file).st_mode & 0o777 == 0o600, oct(os.stat(key_file).st_mode)
    with open(key_file, encoding='ascii') as handle:
        assert len(base64.b64decode(handle.read().strip(), validate=True)) == 32
    key_mount = next(volume for volume in api['volumes'] if volume['target'] == '/run/secrets/studio-secrets.kek')
    assert key_mount['source'] == key_file and key_mount.get('read_only') is True, key_mount
    assert api['environment']['Secrets__KeyFile'] == '/run/secrets/studio-secrets.kek', api['environment']
    data_dir = os.path.join(work, name, 'data')
    assert not key_file.startswith(data_dir + os.sep), (key_file, data_dir)
    assert int(api['mem_limit']) == 20 * 1024 ** 3, api.get('mem_limit')
    # Agent CLI and build scratch files go to disk, not into the API memory limit.
    assert mounts(api)['/tmp'] == os.path.join(data_dir, 'api-tmp'), api['volumes']
    assert not api.get('tmpfs'), api.get('tmpfs')
    assert os.stat(os.path.join(data_dir, 'api-tmp')).st_mode & 0o777 == 0o700
    for service_name, service in rendered['services'].items():
        hardened(service_name, service)
    assert frontend.get('read_only') is True and edge.get('read_only') is True, 'frontend and edge run read-only'
    assert all('cap_add' not in service for service in rendered['services'].values()), 'no capabilities are added back'
    assert re.fullmatch(r'caddy@sha256:[0-9a-f]{64}', edge['image']), edge['image']
    assert api['environment']['Security__TrustedProxyAddresses'] == '172.30.83.3,172.30.83.2', api['environment']
    assert api['environment']['Security__PublicCloudflareEdge'] == public_edge, api['environment']
    assert 'ports' not in api and 'ports' not in frontend, 'only the edge may publish ports'
    assert env['STUDIO_BACKUP_DESTINATION'] == '', (name, env)
    # AGT-3574: scheduled backups with a key outside the data directory and read-only sources.
    backup_key_dir = os.path.join(work, name, 'stack', 'keys', 'backup')
    assert env['STUDIO_BACKUP_KEY_DIR'] == backup_key_dir, (name, env)
    assert env['STUDIO_BACKUP_TARGET'] == 'none', (name, env)
    backup_key = os.path.join(backup_key_dir, 'backup.key')
    assert os.stat(backup_key).st_mode & 0o777 == 0o600, oct(os.stat(backup_key).st_mode)
    with open(backup_key, encoding='ascii') as handle:
        assert len(base64.b64decode(handle.read().strip(), validate=True)) == 32
    api_mounts = {volume['target']: volume for volume in api['volumes']}
    assert api_mounts['/run/secrets/studio-backup']['source'] == backup_key_dir, api_mounts
    assert api_mounts['/run/secrets/studio-backup'].get('read_only') is True, api_mounts
    for target in ('/run/backup-sources/stack', '/run/backup-sources/caddy-data', '/run/backup-sources/origin-pull', '/run/backup-target'):
        assert api_mounts[target].get('read_only') is True, (target, api_mounts)
    assert api_mounts['/data/backups']['source'] == os.path.join(data_dir, 'backups'), api_mounts
    assert os.stat(os.path.join(data_dir, 'backups')).st_mode & 0o777 == 0o700
    assert api['environment']['Backup__KeyFile'] == '/run/secrets/studio-backup/backup.key', api['environment']
    assert api['environment']['Backup__Sources__stack__Exclude__0'] == 'keys', api['environment']
    for source, host in (('quality-data', '/srv/agent-studio/quality/data'),
                         ('quality-registry', '/srv/agent-studio/quality/registry')):
        target = '/run/backup-sources/' + source
        assert api_mounts[target]['source'] == host, (source, api_mounts)
        assert api_mounts[target].get('read_only') is True, (source, api_mounts)
        assert api['environment']['Backup__Sources__' + source + '__Path'] == target, api['environment']
        assert api['environment']['Backup__Sources__' + source + '__Optional'] == 'true', api['environment']
    assert api['environment']['Backup__Target__Kind'] == 'none', api['environment']
    # AGT-4758: the deploy-written runtime compatibility catalog, read-only for the API and its agents.
    catalog = os.path.join(data_dir, 'runtime-compatibility')
    assert api['environment']['RuntimeCompatibility__ArtifactRoot'] == '/run/runtime-compatibility', api['environment']
    assert api_mounts['/run/runtime-compatibility']['source'] == catalog, api_mounts
    assert api_mounts['/run/runtime-compatibility'].get('read_only') is True, api_mounts
    assert os.stat(catalog).st_mode & 0o777 == 0o755, oct(os.stat(catalog).st_mode)
print('Compose render passed for public, Cloudflare, direct-access and private modes.')
PY

for source in quality-data quality-registry; do
  grep -q -- "--target $source=/data/$source" "$stack/restore-backup.sh"
  grep -q -- "/srv/agent-studio/quality/${source#quality-}:/data/$source" "$stack/restore-backup.sh"
done

# The API memory limit is one setting in .env.
limit="$(STUDIO_API_MEMORY_LIMIT=24g docker compose --project-directory "$work/public/stack" -f "$work/public/stack/compose.yaml" \
  --env-file "$work/public/stack/.env" config --format json | python3 -c 'import json, sys; print(json.load(sys.stdin)["services"]["api"]["mem_limit"])')"
if [ "$limit" != $((24 * 1024 * 1024 * 1024)) ]; then
  echo "STUDIO_API_MEMORY_LIMIT did not set the API memory limit: $limit" >&2
  exit 1
fi

# AGT-4758: the deploy records the SSH gate release under the gate host's own setting name.
STUDIO_GATE_SSH_HOST=kori-gate STUDIO_GATE_RELEASE=gate-release STUDIO_GATE_REVISION="$(printf 'a%.0s' {1..40})" \
  docker compose --project-directory "$work/public/stack" -f "$work/public/stack/compose.yaml" \
  --env-file "$work/public/stack/.env" config --format json | python3 -c '
import json, sys
environment = json.load(sys.stdin)["services"]["api"]["environment"]
assert environment["RuntimeCompatibility__SshReleases__kori-gate__Release"] == "gate-release", environment
assert environment["RuntimeCompatibility__SshReleases__kori-gate__Revision"] == "a" * 40, environment
assert environment["RemoteGate__SshHost"] == "kori-gate", environment
'

# Compose must refuse an installation without a secret store key.
grep -v '^STUDIO_SECRETS_KEY_FILE=' "$work/public/stack/.env" > "$work/missing-key.env"
if env -u STUDIO_SECRETS_KEY_FILE docker compose \
  --project-directory "$work/public/stack" -f "$work/public/stack/compose.yaml" \
  --env-file "$work/missing-key.env" config > /dev/null 2>&1; then
  echo 'Compose accepted a missing secret store key' >&2
  exit 1
fi

# Compose must refuse an installation whose security mode was never selected.
grep -v '^STUDIO_PUBLIC_CLOUDFLARE_EDGE=' "$work/public/stack/.env" > "$work/missing-edge.env"
if env -u STUDIO_PUBLIC_CLOUDFLARE_EDGE docker compose \
  --project-directory "$work/public/stack" -f "$work/public/stack/compose.yaml" \
  --env-file "$work/missing-edge.env" config > /dev/null 2>&1; then
  echo 'Compose accepted a missing public edge flag' >&2
  exit 1
fi

openssl req -x509 -newkey rsa:2048 -nodes -days 1 \
  -keyout "$work/cloudflare/data/origin-pull/test-ca.key" \
  -out "$work/cloudflare/data/origin-pull/ca.pem" \
  -subj '/CN=studio-test-ca' > /dev/null 2>&1
bash "$work/cloudflare/stack/check-edge-config.sh" "$stack" > /dev/null
python3 "$repo_root/scripts/monolith-networked-apps.test.py"
sed -i 's|STUDIO_PUBLIC_CLOUDFLARE_EDGE=true|STUDIO_PUBLIC_CLOUDFLARE_EDGE=false|' "$work/cloudflare/stack/.env"
if bash "$work/cloudflare/stack/check-edge-config.sh" "$stack" > /dev/null 2>&1; then
  echo 'Public edge check accepted a disabled Cloudflare login boundary' >&2
  exit 1
fi

# Adapting proves the Caddyfiles parse and shows what the edge trusts.
# adapt <Caddyfile> [allow-direct] [output name]
adapt() {
  local output="${3:-$1}"
  docker run --rm -e STUDIO_DOMAIN=studio.example.test -e QUALITY_DOMAIN=quality.example.test -e STUDIO_ACCESS_AUTH_URL -e STUDIO_CLOUDFLARE_ALLOW_DIRECT="${2:-false}" \
    -v "$stack/$1:/etc/caddy/Caddyfile:ro" \
    -v "$stack/cloudflare-ips.caddy:/etc/caddy/cloudflare-ips.caddy:ro" \
    "$caddy_image" caddy adapt --config /etc/caddy/Caddyfile > "$work/$output.json" 2> "$work/$output.log" || {
    cat "$work/$output.log" >&2
    exit 1
  }
}
for caddyfile in Caddyfile.public Caddyfile.private Caddyfile.cloudflare Caddyfile.frontend; do
  adapt "$caddyfile"
done
adapt Caddyfile.cloudflare true Caddyfile.cloudflare-direct
# The disabled snippet must adapt to exactly the prior Studio/Quality routes.
sed '/^(studio-apps-false) {/,$d' "$stack/Caddyfile.cloudflare" > "$work/Caddyfile.cloudflare-legacy"
docker run --rm -e STUDIO_DOMAIN=studio.example.test -e QUALITY_DOMAIN=quality.example.test -e STUDIO_ACCESS_AUTH_URL -e STUDIO_CLOUDFLARE_ALLOW_DIRECT=false \
  -v "$work/Caddyfile.cloudflare-legacy:/etc/caddy/Caddyfile:ro" \
  -v "$stack/cloudflare-ips.caddy:/etc/caddy/cloudflare-ips.caddy:ro" \
  "$caddy_image" caddy adapt --config /etc/caddy/Caddyfile > "$work/Caddyfile.cloudflare-legacy.json"
cmp "$work/Caddyfile.cloudflare.json" "$work/Caddyfile.cloudflare-legacy.json"
docker run --rm -e STUDIO_DOMAIN=studio.example.test -e QUALITY_DOMAIN=quality.example.test -e STUDIO_ACCESS_AUTH_URL \
  -e STUDIO_APPS_ENABLED=true -e STUDIO_APPS_DOMAIN=example.test \
  -e STUDIO_APPS_UPSTREAM=unix//run/studio-apps/edge.sock \
  -v "$stack/Caddyfile.cloudflare:/etc/caddy/Caddyfile:ro" \
  -v "$stack/cloudflare-ips.caddy:/etc/caddy/cloudflare-ips.caddy:ro" \
  "$caddy_image" caddy adapt --config /etc/caddy/Caddyfile > "$work/Caddyfile.cloudflare-apps.json"
python3 - "$work" <<'APPS'
import json, pathlib, sys
root = pathlib.Path(sys.argv[1])
legacy = json.loads((root / 'Caddyfile.cloudflare.json').read_text())
enabled = json.loads((root / 'Caddyfile.cloudflare-apps.json').read_text())
assert '*.example.test' not in json.dumps(legacy)
servers = enabled['apps']['http']['servers'].values()
site = next(route for server in servers for route in server['routes']
            if any('*.example.test' in match.get('host', []) for match in route.get('match', [])))
handlers = site['handle'][0]['routes']
assert handlers[0]['match'][0]['vars']['{http.vars.trusted_proxy}'] == ['false']
assert handlers[0]['handle'][0]['status_code'] == 403
proxy = handlers[1]['handle'][0]
assert proxy['upstreams'] == [{'dial': 'unix//run/studio-apps/edge.sock'}]
assert proxy['headers']['request']['set']['Host'] == ['{http.request.host}']
assert 'agentstudio-(session|csrf)' in proxy['headers']['request']['replace']['Cookie'][0]['search_regexp']
policy = next(policy for server in servers for policy in server.get('tls_connection_policies', [])
              if '*.example.test' in policy.get('match', {}).get('sni', []))
assert policy['client_authentication']['mode'] == 'require_and_verify'
assert policy['client_authentication']['ca']['pem_files'] == ['/etc/caddy/origin-pull/ca.pem']
assert 'apps-origin.pem' in json.dumps(enabled)
APPS
if docker run --rm -e STUDIO_DOMAIN=studio.example.test -e QUALITY_DOMAIN=quality.example.test -e STUDIO_ACCESS_AUTH_URL -e STUDIO_CLOUDFLARE_ALLOW_DIRECT=yes \
  -v "$stack/Caddyfile.cloudflare:/etc/caddy/Caddyfile:ro" \
  -v "$stack/cloudflare-ips.caddy:/etc/caddy/cloudflare-ips.caddy:ro" \
  "$caddy_image" caddy adapt --config /etc/caddy/Caddyfile > /dev/null 2>&1; then
  echo 'Caddyfile.cloudflare accepted STUDIO_CLOUDFLARE_ALLOW_DIRECT=yes' >&2
  exit 1
fi
python3 - "$work" "$stack/cloudflare-ips.caddy" "$stack/Caddyfile.frontend" <<'PY'
import ipaddress, json, os, re, sys
work, ranges_file, frontend_file = sys.argv[1:4]

def adapted(name):
    with open(os.path.join(work, name + '.json'), encoding='utf-8') as handle:
        return json.load(handle)['apps']['http']['servers']

listed = re.findall(r'^\s*([0-9A-Fa-f.:]+/\d+)', open(ranges_file, encoding='utf-8').read(), re.M)
assert listed, 'cloudflare-ips.caddy lists no ranges'
for cidr in listed:
    ipaddress.ip_network(cidr)
assert any(':' in cidr for cidr in listed) and any('.' in cidr for cidr in listed), listed

servers = adapted('Caddyfile.cloudflare')
site = next(server for server in servers.values() if ':443' in server['listen'])
assert site['trusted_proxies'] == {'source': 'static', 'ranges': listed}, site['trusted_proxies']
assert site['client_ip_headers'] == ['CF-Connecting-IP'], site.get('client_ip_headers')
assert site.get('trusted_proxies_strict') == 1, site
config = json.dumps(site)
assert '{http.vars.trusted_proxy}' in config and '{env.STUDIO_CLOUDFLARE_ALLOW_DIRECT}' in config, config

def requires_origin_pull(server):
    return any(policy.get('client_authentication') == {
        'ca': {'pem_files': ['/etc/caddy/origin-pull/ca.pem'], 'provider': 'file'},
        'mode': 'require_and_verify',
    } for policy in server.get('tls_connection_policies', []))

assert requires_origin_pull(site), site
direct = next(server for server in adapted('Caddyfile.cloudflare-direct').values() if ':443' in server['listen'])
assert requires_origin_pull(direct), direct
assert direct['trusted_proxies'] == site['trusted_proxies'], direct

public = next(server for server in adapted('Caddyfile.public').values() if ':443' in server['listen'])
assert public['trusted_proxies'] == {'source': 'static', 'ranges': listed}, public
assert public['client_ip_headers'] == ['CF-Connecting-IP'], public
assert requires_origin_pull(public), public
public_matchers = re.findall(r'@cloudflare remote_ip (.+)', open(os.path.join(os.path.dirname(ranges_file), 'Caddyfile.public'), encoding='utf-8').read())
assert len(public_matchers) == 1 and public_matchers[0].split() == listed, public_matchers
for server in adapted('Caddyfile.private').values():
    assert 'trusted_proxies' not in server, server
    assert 'client_ip_headers' not in server, server

frontend = adapted('Caddyfile.frontend')['srv0']
assert frontend['trusted_proxies']['ranges'] == ['172.30.83.2/32'], frontend['trusted_proxies']
text = json.dumps(frontend)
assert "frame-ancestors 'self'" in text and 'SAMEORIGIN' in text, text
assert re.search(r'header_up X-Forwarded-For \{client_ip\}', open(frontend_file, encoding='utf-8').read())
print('Caddy adapt passed: edge modes trust Cloudflare ranges; the frontend trusts only the edge.')
PY

# The range update accepts only CIDR lists and leaves the file alone when
# nothing changed.
mkdir -p "$work/ranges-source" "$work/ranges-stack"
cp "$stack/update-cloudflare-ips.sh" "$stack/cloudflare-ips.caddy" "$stack/Caddyfile.public" "$work/ranges-stack/"
sed -n 's/^[[:space:]]*\([0-9.]*\/[0-9]*\).*/\1/p' "$stack/cloudflare-ips.caddy" > "$work/ranges-source/ips-v4"
sed -n 's/^[[:space:]]*\([0-9A-Fa-f]*:[0-9A-Fa-f:]*\/[0-9]*\).*/\1/p' "$stack/cloudflare-ips.caddy" > "$work/ranges-source/ips-v6"
export CLOUDFLARE_IPS_BASE_URL="file://$work/ranges-source"
bash "$work/ranges-stack/update-cloudflare-ips.sh" --check > /dev/null
cmp -s "$stack/cloudflare-ips.caddy" "$work/ranges-stack/cloudflare-ips.caddy"

printf '203.0.113.0/24\n' >> "$work/ranges-source/ips-v4"
if bash "$work/ranges-stack/update-cloudflare-ips.sh" --check > /dev/null 2>&1; then
  echo 'update-cloudflare-ips.sh --check missed a published range change' >&2
  exit 1
fi
cmp -s "$stack/cloudflare-ips.caddy" "$work/ranges-stack/cloudflare-ips.caddy"
bash "$work/ranges-stack/update-cloudflare-ips.sh" > /dev/null
grep -q '^	203\.0\.113\.0/24 \\$' "$work/ranges-stack/cloudflare-ips.caddy"
grep -q '@cloudflare remote_ip .*203\.0\.113\.0/24' "$work/ranges-stack/Caddyfile.public"
docker run --rm -v "$work/ranges-stack/cloudflare-ips.caddy:/etc/caddy/cloudflare-ips.caddy:ro" \
  -v "$stack/Caddyfile.cloudflare:/etc/caddy/Caddyfile:ro" -e STUDIO_DOMAIN=studio.example.test \
  -e QUALITY_DOMAIN=quality.example.test -e STUDIO_ACCESS_AUTH_URL \
  "$caddy_image" caddy adapt --config /etc/caddy/Caddyfile 2> /dev/null | grep -q '"203.0.113.0/24"'

printf 'not-a-range\n' >> "$work/ranges-source/ips-v6"
cp "$work/ranges-stack/cloudflare-ips.caddy" "$work/ranges-before"
if bash "$work/ranges-stack/update-cloudflare-ips.sh" > /dev/null 2>&1; then
  echo 'update-cloudflare-ips.sh accepted a malformed range' >&2
  exit 1
fi
cmp -s "$work/ranges-before" "$work/ranges-stack/cloudflare-ips.caddy"

# A range wider than IPv4 /12 or IPv6 /24 would trust arbitrary peers.
refuse_ranges() {
  local label="$1" family="$2" entry="$3"
  rm -rf "$work/wide-source"
  mkdir -p "$work/wide-source"
  sed -n 's/^[[:space:]]*\([0-9.]*\/[0-9]*\).*/\1/p' "$work/ranges-before" > "$work/wide-source/ips-v4"
  sed -n 's/^[[:space:]]*\([0-9A-Fa-f]*:[0-9A-Fa-f:]*\/[0-9]*\).*/\1/p' "$work/ranges-before" > "$work/wide-source/ips-v6"
  printf '%s\n' "$entry" >> "$work/wide-source/$family"
  if CLOUDFLARE_IPS_BASE_URL="file://$work/wide-source" bash "$work/ranges-stack/update-cloudflare-ips.sh" > /dev/null 2> "$work/wide.log"; then
    echo "update-cloudflare-ips.sh accepted $label $entry" >&2
    exit 1
  fi
  grep -q "Refusing $entry" "$work/wide.log"
  cmp -s "$work/ranges-before" "$work/ranges-stack/cloudflare-ips.caddy"
}
refuse_ranges 'the IPv4 catch-all' ips-v4 0.0.0.0/0
refuse_ranges 'an IPv4 range wider than /12' ips-v4 10.0.0.0/11
refuse_ranges 'the IPv6 catch-all' ips-v6 ::/0
refuse_ranges 'an IPv6 range wider than /24' ips-v6 2400::/23

# Without a test base URL, curl may use and follow only HTTPS.
mkdir -p "$work/curl-bin"
cat > "$work/curl-bin/curl" <<STUB
#!/usr/bin/env bash
printf '%s\n' "\$@" > "$work/curl-args"
exit 7
STUB
chmod +x "$work/curl-bin/curl"
if env -u CLOUDFLARE_IPS_BASE_URL PATH="$work/curl-bin:$PATH" bash "$work/ranges-stack/update-cloudflare-ips.sh" --check > /dev/null 2>&1; then
  echo 'update-cloudflare-ips.sh succeeded with a failing curl' >&2
  exit 1
fi
tr '\n' ' ' < "$work/curl-args" | grep -q -- "--proto =https --proto-redir =https .* https://www.cloudflare.com/ips-v4"
CLOUDFLARE_IPS_BASE_URL="file://$work/ranges-source" PATH="$work/curl-bin:$PATH" \
  bash "$work/ranges-stack/update-cloudflare-ips.sh" --check > /dev/null 2>&1 || true
if grep -q -- '--proto' "$work/curl-args"; then
  echo 'update-cloudflare-ips.sh restricted protocols for a test base URL' >&2
  exit 1
fi
echo 'Cloudflare range update passed: unchanged lists keep the file, changes are detected, malformed and over-wide lists are refused, HTTPS only by default.'
