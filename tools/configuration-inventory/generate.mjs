import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync, readdirSync, renameSync, writeFileSync, rmSync } from 'node:fs';
import { createRequire } from 'node:module';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../..', import.meta.url));
const require = createRequire(new URL('../../frontend/package.json', import.meta.url));
const { load } = require('js-yaml');
const ts = require('typescript');
const read = file => readFileSync(path.join(root, file), 'utf8');
const readJson = file => JSON.parse(read(file));
const project = 'tools/configuration-inventory/ConfigurationInventory.csproj';
const document = 'docs/operations/production-configuration.md';
const command = 'node tools/configuration-inventory/generate.mjs';
const website = 'deploy/compose/monolith-networked';
const monolith = 'deploy/compose/monolith';
const control = 'deploy/compose/control-plane';

const args = process.argv.slice(2);
if (args.length !== 1 || !['--write', '--check'].includes(args[0])) {
  console.error(`Usage: ${command} --write | --check`);
  process.exit(2);
}

function envAssignments(text) {
  return Object.fromEntries([...text.matchAll(/^([A-Za-z_][\w]*)=(.*)$/gm)].map(([, key, value]) =>
    [key, value.trim().replace(/^(["'])(.*)\1$/, '$2')]));
}

function composeValue(value, variables) {
  if (value == null) return '<host environment>';
  // Resolve innermost substitutions first, including Compose's nested defaults.
  let previous;
  let result = String(value);
  do {
    previous = result;
    result = result.replace(/\$\{([A-Z_][\w]*)(?:(:-|-|:\?|\?)([^{}]*))?\}/g,
      (_, key, operator, argument) => {
        if (Object.hasOwn(variables, key) && (variables[key] !== '' || !operator?.startsWith(':'))) {
          return variables[key];
        }
        if (operator?.endsWith('-')) return argument;
        return '<' + key + (operator?.endsWith('?') ? ' required' : '') + '>';
      });
  } while (result !== previous && /\$\{/.test(result));
  return result;
}

function flatten(value, prefix = '', entries = {}) {
  if (value && typeof value === 'object' && Object.keys(value).length) {
    for (const [key, child] of Object.entries(value)) {
      if (!key.startsWith('//')) flatten(child, prefix ? prefix + ':' + key : key, entries);
    }
  } else {
    entries[prefix] = Array.isArray(value) ? '[]' : value && typeof value === 'object' ? '{}' : value;
  }
  return entries;
}

function imageEnvironment(area) {
  const dockerfile = read(area + '/Dockerfile').replace(/\\\r?\n/g, ' ');
  return Object.assign({}, ...[...dockerfile.matchAll(/^ENV (.+)$/gm)].map(([, assignments]) =>
    envAssignments(assignments.match(/\w+=(?:"[^"]*"|'[^']*'|\S*)/g).join('\n'))));
}

const installer = read(website + '/setup.sh');
const installerEnv = envAssignments(installer.match(/cat > \.env <<EOF\r?\n([\s\S]*?)^EOF$/m)[1]);
for (const [key, value] of Object.entries(installerEnv)) {
  installerEnv[key] = value.replace(/\$(\w+)/g, (_, variable) => '<' + variable + '>');
}
const edgeDefaults = [...installer.matchAll(/^\s*public_edge=(true|false)$/gm)].map(match => match[1]);
installerEnv.STUDIO_PUBLIC_CLOUDFLARE_EDGE = [...new Set(edgeDefaults)].join(' / ') + ' (private / public setup)';

const composeFiles = new Map();
function deployment(label, file, serviceName, area, env = {}, config = {}) {
  if (!composeFiles.has(file)) {
    composeFiles.set(file, load(read(file)));
  }
  const service = composeFiles.get(file).services[serviceName];
  let environment = service.environment ?? {};
  if (Array.isArray(environment)) {
    environment = Object.fromEntries(environment.map(item => {
      const equals = item.indexOf('=');
      return equals < 0 ? [item, null] : [item.slice(0, equals), item.slice(equals + 1)];
    }));
  }
  const serviceEnv = {};
  for (const entry of typeof service.env_file === 'string' ? [service.env_file] : service.env_file ?? []) {
    const fileName = typeof entry === 'string' ? entry : entry.path;
    const relative = path.posix.normalize(path.posix.join(path.posix.dirname(file), fileName));
    if (/\.env\.(?:example|template)$/.test(relative) && !relative.startsWith('../')) {
      Object.assign(serviceEnv, envAssignments(read(relative)));
    }
  }
  const values = new Map();
  for (const [key, value] of Object.entries(config)) {
    values.set(key.toLowerCase(), [key, display(value)]);
  }
  for (const [name, rawValue] of Object.entries({ ...imageEnvironment(area), ...serviceEnv, ...environment })) {
    const key = name.replaceAll('__', ':');
    const value = composeValue(rawValue, env);
    values.set(key.toLowerCase(), [key, display(value)]);
  }
  return { label, values };
}

function template(label, file) {
  return { label, values: new Map(Object.entries(envAssignments(read(file)))
    .map(([key, value]) => [key.toLowerCase(), [key, display(value)]])) };
}

const oneBox = 'docker-compose.yml';
const oneBoxEnv = envAssignments(read('.env.example'));
const controlEnv = envAssignments(read(control + '/.env.example'));
const monolithEnv = envAssignments(read(monolith + '/.env.example'));
const profiles = {
  backend: [
    deployment('Website', website + '/compose.yaml', 'api', 'backend', installerEnv),
    deployment('One-box', oneBox, 'orchestrator-api', 'backend', oneBoxEnv),
    deployment('Monolith example', monolith + '/compose.yaml', 'orchestrator-api', 'backend', monolithEnv,
      flatten(readJson(monolith + '/appsettings.Production.json.example'))),
  ],
  runner: [
    deployment('Coding', oneBox, 'agent-host-distributed', 'runner', oneBoxEnv),
    deployment('Review', oneBox, 'agent-host-review-distributed', 'runner', oneBoxEnv),
    deployment('Integration', oneBox, 'agent-host-integration-distributed', 'runner', oneBoxEnv),
    template('Runner service example', 'deploy/release/agent-host/runner.env.template'),
  ],
  'task-server': [
    deployment('One-box', oneBox, 'task-server', 'task-server', oneBoxEnv),
    deployment('Control plane', control + '/compose.yaml', 'task-server', 'task-server', controlEnv),
    template('Task Server service example', 'deploy/release/agent-orchestrator/config/server.env.template'),
  ],
  frontend: [
    deployment('Website', website + '/compose.yaml', 'frontend', 'frontend', installerEnv),
    deployment('One-box', oneBox, 'web', 'frontend', oneBoxEnv),
    { label: 'Monolith example', values: new Map() },
  ],
};

function display(value) {
  return value == null ? 'unset' : value === '' ? '""' : String(value);
}

function frontendFlags(entries) {
  const area = 'frontend';
  const angular = readJson('frontend/angular.json').projects.frontend.architect.build;
  const production = angular.configurations.production;
  const files = new Set(readdirSync(path.join(root, 'frontend/src'), { recursive: true })
    .filter(file => /(?:^|[/\\])environment(?:\.[\w-]+)?\.ts$/.test(file))
    .map(file => 'frontend/src/' + file.replaceAll('\\', '/')));
  for (const replacement of production.fileReplacements ?? []) {
    files.add('frontend/' + replacement.replace);
  }
  function environment(file) {
    const source = ts.createSourceFile(file, read(file), ts.ScriptTarget.Latest, true);
    return source.statements.filter(ts.isVariableStatement)
      .flatMap(statement => statement.declarationList.declarations)
      .find(declaration => declaration.name.getText() === 'environment')?.initializer;
  }
  for (const file of files) {
    const base = environment(file);
    if (!base || !ts.isObjectLiteralExpression(base)) continue;
    const replacement = production.fileReplacements?.find(item => 'frontend/' + item.replace === file);
    const deployed = replacement ? environment('frontend/' + replacement.with) : base;
    if (!deployed || !ts.isObjectLiteralExpression(deployed)) {
      throw new Error('Expected an environment object for ' + file);
    }
    const defaults = new Map(base.properties.filter(ts.isPropertyAssignment)
      .map(property => [property.name.getText(), property.initializer.getText()]));
    const deployedValues = new Map(deployed.properties.filter(ts.isPropertyAssignment)
      .map(property => [property.name.getText(), property.initializer.getText()]));
    for (const name of new Set([...defaults.keys(), ...deployedValues.keys()])) {
      const key = 'environment.' + name;
      entries.push({ Area: area, Key: key, Default: defaults.get(name) ?? 'unset', Source: file });
      for (const profile of profiles.frontend) {
        profile.values.set(key.toLowerCase(), [key, deployedValues.get(name) ?? 'unset']);
      }
    }
  }

  for (const file of readdirSync(path.join(root, 'frontend/src/app'), { recursive: true })) {
    if (!file.endsWith('.ts') || file.endsWith('.spec.ts')) continue;
    const source = 'frontend/src/app/' + file.replaceAll('\\', '/');
    const ast = ts.createSourceFile(source, read(source), ts.ScriptTarget.Latest, true);
    function scan(node) {
      if (ts.isPropertyAccessExpression(node) && /^__[A-Z][A-Z_\d]+__$/.test(node.name.text)
        && /^\(?\s*(window|globalThis)\b/.test(node.expression.getText())) {
        entries.push({ Area: area, Key: node.name.text, Default: 'unset', Source: source });
      }
      ts.forEachChild(node, scan);
    }
    scan(ast);
  }

  const buildSource = 'frontend/scripts/build-studio.mjs';
  const buildKeys = new Set([
    ...Object.keys(angular.options.define ?? {}), ...Object.keys(production.define ?? {}),
    ...[...read(buildSource).matchAll(/['"]--define['"],\s*[`'"]([A-Z_][\w]*)=/g)].map(match => match[1]),
  ]);
  for (const key of buildKeys) {
    entries.push({ Area: area, Key: key, Default: 'unset', Source: buildSource });
    for (const profile of profiles.frontend) {
      const explicit = production.define?.[key] ?? angular.options.define?.[key];
      const buildValue = explicit == null
        ? (profile.label === 'Monolith example' ? '<prebuilt bundle value>' : 'unset (Docker build)')
        : display(explicit);
      profile.values.set(key.toLowerCase(), [key, buildValue]);
    }
  }

  const auth = 'frontend/src/app/services/auth.service.ts';
  const authSource = read(auth);
  const standalone = authSource.match(/\bstandaloneTaskServer:\s*(true|false)/)?.[1];
  if (!standalone) throw new Error('Review the frontend standalone auth mapping.');
  entries.push({ Area: area, Key: 'standaloneTaskServer', Default: 'false (absent until standalone auth responds)', Source: auth });
  // Networked monolith auth wins before the UI attempts the v1 auth route.
  const distributedProxy = read('deploy/compose/Caddyfile');
  const v1Route = distributedProxy.match(/^\s*(@\S+)\s+path\s+[^\n]*\/api\/v1\/\*/m)?.[1];
  for (const profile of profiles.frontend) {
    const backendProfile = profiles.backend.find(deployment => deployment.label === profile.label);
    const networked = backendProfile?.values.get('security:profile')?.[1] === 'networked';
    const routesToBff = profile.values.has('studio_bff_upstream') && v1Route
      && distributedProxy.includes('handle ' + v1Route + ' {')
      && distributedProxy.includes('reverse_proxy {$STUDIO_BFF_UPSTREAM:');
    const value = !networked && routesToBff ? standalone + ' (standalone auth response)' : 'false (monolith auth)';
    profile.values.set('standalonetaskserver', ['standaloneTaskServer', value]);
  }
}

function markdownCell(value) {
  return value.replace(/\s+/g, ' ').replaceAll('|', '&#124;').replaceAll('<', '&lt;').replaceAll('>', '&gt;');
}

function code(value) {
  return `<code>${markdownCell(value.replaceAll('&', '&amp;'))}</code>`;
}

function confidential(key) {
  return /(?:key|token|password|secret|credential|bootstrapcode)(?:value)?$/i.test(key.replaceAll('_', '').replaceAll('-', ''))
    && !/(?:public|fingerprint|url|mode|name|enabled|target)/i.test(key);
}

function valueCell(key, value) {
  if (confidential(key) && value && !['unset', '""', '[]'].includes(value) && !value.startsWith('<')) {
    return 'Configured (value omitted)';
  }
  return code(value);
}

const entries = JSON.parse(execFileSync('dotnet', [
  'run', '--project', project, '--no-launch-profile', '--verbosity', 'quiet', '--', root,
], {
  cwd: root, encoding: 'utf8', maxBuffer: 16 * 1024 * 1024,
  env: { ...process.env, DOTNET_NOLOGO: '1' },
}).trimEnd().split(/\r?\n/).at(-1));
frontendFlags(entries);

const telemetryGate = entries.find(entry => entry.Area === 'backend' && entry.Key === 'Telemetry:Enabled'
  && /GetValue<bool\?>\("Telemetry:Enabled"\)\s*!=\s*false/.test(read(entry.Source)));
if (telemetryGate) {
  entries.push({ ...telemetryGate, Default: 'unset (enabled)', Rank: 2 });
}
const modeParser = 'backend/Features/Runner/OrchestrationExecutionMode.cs';
const transitionDefault = read(modeParser).match(/if \(string\.IsNullOrWhiteSpace\(configured\)\)\s*return OrchestrationExecutionMode\.(\w+);/)?.[1];
if (!transitionDefault) throw new Error('Review the orchestration mode parser fallback.');
for (const entry of entries.filter(entry => entry.Area === 'backend' && entry.Key.startsWith('Orchestration:Transitions:'))) {
  entries.push({ ...entry, Default: transitionDefault, Rank: 2, Source: modeParser });
}

const headers = {
  backend: 'Backend', runner: 'Runner', 'task-server': 'Task Server', frontend: 'Frontend',
};
const lines = [
  '# Production configuration inventory', '',
  '<!-- Generated by ' + command + ' --write. -->', '',
  'Regenerate from the repository root with `' + command + ' --write` with the repository .NET SDK and frontend dependencies installed. Frontend lint runs the same generator with `--check`.', '',
  'Defaults come from base `appsettings.json`, bound options, configuration reads, and runner environment readers. A code expression describes a computed fallback. Multiple values indicate different fallbacks at different call sites. `unset` indicates an absent value. `section` indicates a configuration subtree. Braces in a key denote a family of keys assembled at runtime.', '',
  'Deployment columns show values declared by the checked-in setup. **Default** means the deployment inherits the default column. An angle-bracketed name identifies an installer or operator input. The table excludes live host environment, secret contents, and workspace or project data. Credential file paths are included.', '',
  '- **Website** uses the [networked Compose stack](../../deploy/compose/monolith-networked/compose.yaml) and [installer-generated environment](../../deploy/compose/monolith-networked/setup.sh). The website runs the monolith API. Runner enrollment and host environment files are site-specific.',
  '- **One-box** uses the [published-image Compose stack](../../docker-compose.yml), its [.env example](../../.env.example), and Dockerfile defaults. Coding and review can also load an optional operator-supplied `runner.env`. The [runner service template](../../deploy/release/agent-host/runner.env.template) shows inputs for a separately installed runner.',
  '- **Monolith example** uses the [monolith Compose stack](../../deploy/compose/monolith/compose.yaml), its [.env example](../../deploy/compose/monolith/.env.example), and its [Production JSON example](../../deploy/compose/monolith/appsettings.Production.json.example).',
  '- **Control plane** uses the [control-plane Compose stack](../../deploy/compose/control-plane/compose.yaml) and its [.env example](../../deploy/compose/control-plane/.env.example). The [Task Server service template](../../deploy/release/agent-orchestrator/config/server.env.template) supplies examples for a host installation.',
  '', 'A persisted rollout decision takes precedence over its `Orchestration:Transitions:…` setting.',
  '', 'Task Server bootstrap reads `LISTEN_URL`, `STORE_PATH`, `BACKUP_PATH`, and `AUTH` ahead of their `TaskServer:` counterparts. These deployment variables appear on their own rows. The runner image starts the host in `--poll` mode.',
  '', '`Quota:TtlSeconds` (10 minutes) is how long a Claude or Codex host reading counts for admission near a limit. A reading counts for 45 minutes when every window reports a percentage and every percentage is below 70. An unconfirmed reading, for example after a run reported a usage limit, never gets the 45 minutes. A failed try leaves the last good reading valid until its own end. Both limits of the longer time are constants in [HostQuotaCoordinator.cs](../../contracts/TaskServer.Contracts/HostQuotaCoordinator.cs). Hosts still refresh a reading 150 seconds before `Quota:TtlSeconds` ends, after 7.5 minutes by default.',
];

for (const [area, deployments] of Object.entries(profiles)) {
  const rows = new Map();
  function rowFor(key) {
    const identity = key.toLowerCase();
    if (!rows.has(identity)) rows.set(identity, { key, rank: -1, defaults: new Set(), sources: new Set() });
    return rows.get(identity);
  }
  function add(key, fallback, rank, source) {
    const row = rowFor(key);
    if (source) row.sources.add(source);
    if (fallback == null || rank < row.rank) return;
    if (rank > row.rank) row.defaults.clear();
    row.rank = rank;
    row.defaults.add(fallback);
  }
  for (const entry of entries.filter(entry => entry.Area === area)) {
    add(entry.Key, entry.Default, entry.Rank ?? 0, entry.Source);
  }
  if (['backend', 'task-server'].includes(area)) {
    const settings = area + '/appsettings.json';
    for (const [key, value] of Object.entries(flatten(readJson(settings)))) {
      add(key, display(value), 3, settings);
    }
  }
  for (const { values } of deployments) {
    for (const [key] of values.values()) rowFor(key);
  }

  lines.push('', '## ' + headers[area], '',
    '| Setting | Default | ' + deployments.map(profile => profile.label).join(' | ') + ' | Source |',
    '| --- | --- | ' + deployments.map(() => '---').join(' | ') + ' | --- |');
  for (const [identity, { key, defaults, sources }] of [...rows].sort(([a], [b]) => a < b ? -1 : a > b ? 1 : 0)) {
    const deployed = deployments.map(({ values }) => values.get(identity)?.[1]);
    // Bound sections already appear as qualified keys. Keep otherwise unexpanded sections.
    if (!defaults.size && deployed.every(value => value === undefined)
        && [...rows.keys()].some(other => other.startsWith(identity + ':'))) continue;
    const fallback = defaults.size ? [...defaults].sort().map(value => valueCell(key, value)).join(' / ')
      : sources.size ? 'section' : 'unset';
    const values = deployed.map(value => value === undefined ? 'Default' : valueCell(key, value));
    const links = [...sources].sort().map(source => `[${source.split('/').at(-1)}](../../${source})`);
    lines.push('| ' + [code(key), fallback, ...values, links.join(', ') || 'Deployment files above'].join(' | ') + ' |');
  }
}

const generated = lines.join('\n') + '\n';
const destination = path.join(root, document);
if (args[0] === '--check') {
  if (!existsSync(destination) || read(document).replaceAll('\r\n', '\n') !== generated) {
    console.error(`${document} is out of date. Run ${command} --write.`);
    process.exitCode = 1;
  }
} else {
  const temporary = destination + '.' + process.pid + '.tmp';
  try {
    writeFileSync(temporary, generated, { flag: 'wx' });
    renameSync(temporary, destination);
  } finally {
    rmSync(temporary, { force: true });
  }
}
