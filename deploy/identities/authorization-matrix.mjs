#!/usr/bin/env node
// AGT-5031: dry-run authorization matrix for AGT-DEV and AGT-PROD identities.
//
//   node deploy/identities/authorization-matrix.mjs dry-run [--json] [--matrix <file>]
//     Evaluates every identity against every action and resource (deny by
//     default, allow only an explicit grant), checks the isolation invariants
//     and the expectations in the matrix, prints the result and exits 0 only
//     when all of them hold.
//
//   node deploy/identities/authorization-matrix.mjs authorize --identity <id> --paths <p1,p2,...>
//     Environment-repository write check for a deploy script: exits 0 only when
//     every changed path lies in a folder the identity may write.
//
//   node deploy/identities/authorization-matrix.mjs credential --identity <id>
//     Checks that the credential file the identity's variable names
//     (STUDIO_REGISTRY_TOKEN_FILE or STUDIO_ENV_REPO_KEY_FILE) exists, is a
//     regular owner-only file and lies outside this repository. Never prints it.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
export const REPOSITORY_ROOT = path.resolve(here, '..', '..');
export const DEFAULT_MATRIX = path.join(here, 'authorization-matrix.json');

export function loadMatrix(file = DEFAULT_MATRIX) {
  return JSON.parse(fs.readFileSync(file, 'utf8'));
}

/** True when the identity holds the action on the resource; deny by default. */
export function isAllowed(matrix, identityId, action, resourceId) {
  const identity = matrix.identities.find(item => item.id === identityId);
  if (!identity) return false;
  const implied = matrix.actions[action]?.impliedBy;
  return identity.grants.some(grant => grant.resource === resourceId
    && (grant.action === action || (implied && grant.action === implied)));
}

/** Expands an expectation selector: an identity id, environment:<env> or role:<role>. */
export function selectIdentities(matrix, selector) {
  const [kind, value] = selector.includes(':') ? selector.split(':', 2) : ['id', selector];
  const selected = matrix.identities.filter(identity =>
    kind === 'environment' ? identity.environment === value
      : kind === 'role' ? identity.role === value
        : identity.id === value);
  if (selected.length === 0) throw new Error(`Expectation selector ${selector} matches no identity.`);
  return selected;
}

/** Every identity x action x resource of the action's kind, with the decision. */
export function decisionTable(matrix) {
  const rows = [];
  for (const identity of matrix.identities)
    for (const [action, definition] of Object.entries(matrix.actions))
      for (const resource of matrix.resources.filter(item => item.kind === definition.kind))
        rows.push({ identity: identity.id, environment: identity.environment, action, resource: resource.id,
          resourceEnvironment: resource.environment, allowed: isAllowed(matrix, identity.id, action, resource.id) });
  return rows;
}

/** Structural isolation rules that hold for any matrix of this shape. Returns the violations. */
export function invariantViolations(matrix) {
  const violations = [];
  const resources = new Map(matrix.resources.map(resource => [resource.id, resource]));
  const environments = new Set(Object.keys(matrix.environments));
  const ids = new Set();
  for (const identity of matrix.identities) {
    if (ids.has(identity.id)) violations.push(`${identity.id}: duplicate identity id.`);
    ids.add(identity.id);
    if (!environments.has(identity.environment)) violations.push(`${identity.id}: unknown environment ${identity.environment}.`);
    for (const grant of identity.grants) {
      const resource = resources.get(grant.resource);
      const action = matrix.actions[grant.action];
      if (!resource) { violations.push(`${identity.id}: grant on unknown resource ${grant.resource}.`); continue; }
      if (!action) { violations.push(`${identity.id}: unknown action ${grant.action}.`); continue; }
      if (action.kind !== resource.kind)
        violations.push(`${identity.id}: ${grant.action} does not apply to ${resource.kind} ${resource.id}.`);
      // No identity reaches across installations, in either direction.
      if (resource.environment !== 'release' && identity.environment !== 'release'
        && resource.environment !== identity.environment)
        violations.push(`${identity.id} (${identity.environment}) holds ${grant.action} on ${resource.id} (${resource.environment}).`);
      if (grant.action === 'registry.push' && identity.id !== 'studio-release-builder')
        violations.push(`${identity.id}: only studio-release-builder pushes release images.`);
      if (grant.action === 'envrepo.write' && resource.environment === 'prod' && identity.kind !== 'approved-promotion')
        violations.push(`${identity.id}: clusters/prod/ changes only through an approved promotion.`);
      if (grant.action === 'envrepo.write' && resource.environment === 'dev' && identity.id !== 'studio-dev-deployer')
        violations.push(`${identity.id}: only studio-dev-deployer writes clusters/dev/.`);
      if (identity.role === 'review' && action.write && grant.action !== 'work.claim' && grant.action !== 'provider.bill')
        violations.push(`${identity.id}: review roles only read repositories.`);
    }
    if (identity.kind === 'registry-identity' && identity.id !== 'studio-release-builder'
      && identity.grants.some(grant => grant.action !== 'registry.pull'))
      violations.push(`${identity.id}: a cluster pull identity holds read-only pull access only.`);
    if (identity.id === 'studio-release-builder' && identity.grants.some(grant => grant.action !== 'registry.push'))
      violations.push(`${identity.id}: the release build identity holds push access only.`);
    if (identity.kind === 'runner' && identity.enrolledAt !== identity.environment)
      violations.push(`${identity.id}: a runner enrolls only at its own installation.`);
    const credential = identity.credential ?? {};
    for (const [key, value] of Object.entries(credential))
      if (!['custody', 'fileVariable', 'callback', 'profile'].includes(key) || typeof value !== 'string')
        violations.push(`${identity.id}: credential field ${key} is not allowed; the matrix never holds secrets.`);
    if (credential.fileVariable && !['STUDIO_REGISTRY_TOKEN_FILE', 'STUDIO_ENV_REPO_KEY_FILE'].includes(credential.fileVariable))
      violations.push(`${identity.id}: credentials are read from STUDIO_REGISTRY_TOKEN_FILE or STUDIO_ENV_REPO_KEY_FILE.`);
    if (credential.callback) {
      const origin = matrix.environments[identity.environment]?.origin;
      if (!origin || new URL(credential.callback).origin !== new URL(origin).origin)
        violations.push(`${identity.id}: the App callback must be on its own installation's origin.`);
    }
  }
  const meters = Object.values(matrix.environments).map(item => item.meterLabel).filter(Boolean);
  if (new Set(meters).size !== meters.length) violations.push('Provider meter labels are shared between environments.');
  const origins = Object.values(matrix.environments).map(item => item.origin).filter(Boolean);
  if (new Set(origins.map(origin => new URL(origin).origin)).size !== origins.length)
    violations.push('Installations share an origin.');
  return violations;
}

/** Evaluates the matrix's expectations; each failure names identity, action and resource. */
export function expectationFailures(matrix) {
  const failures = [];
  for (const expectation of matrix.expectations)
    for (const identity of selectIdentities(matrix, expectation.identities)) {
      const allowed = isAllowed(matrix, identity.id, expectation.action, expectation.resource);
      if (allowed !== expectation.allowed)
        failures.push(`${identity.id} ${expectation.action} ${expectation.resource}: ${allowed ? 'allowed' : 'denied'}, expected ${expectation.allowed ? 'allowed' : 'denied'} (${expectation.reason})`);
    }
  return failures;
}

export function dryRun(matrix) {
  const violations = invariantViolations(matrix);
  const failures = violations.length ? [] : expectationFailures(matrix);
  const table = decisionTable(matrix);
  const checks = matrix.expectations.flatMap(expectation =>
    selectIdentities(matrix, expectation.identities).map(identity => ({ identity: identity.id,
      action: expectation.action, resource: expectation.resource, expected: expectation.allowed,
      actual: isAllowed(matrix, identity.id, expectation.action, expectation.resource), reason: expectation.reason })));
  return { ok: violations.length === 0 && failures.length === 0, violations, failures, checks, table };
}

/** Environment-repository paths the identity may write, as folder prefixes. */
export function writableFolders(matrix, identityId) {
  const resources = new Map(matrix.resources.map(resource => [resource.id, resource]));
  const identity = matrix.identities.find(item => item.id === identityId);
  if (!identity) throw new Error(`Unknown identity ${identityId}.`);
  return identity.grants.filter(grant => grant.action === 'envrepo.write')
    .map(grant => resources.get(grant.resource).path);
}

/** Returns the paths outside the identity's writable folders (empty when the push may proceed). */
export function refusedPaths(matrix, identityId, paths) {
  const folders = writableFolders(matrix, identityId);
  return paths.filter(item => {
    const normalized = path.posix.normalize(item.replaceAll('\\', '/'));
    if (normalized.startsWith('../') || normalized.startsWith('/') || normalized === '..') return true;
    return !folders.some(folder => normalized.startsWith(folder));
  });
}

/** Checks the identity's credential file without reading the secret. Returns problems. */
export function credentialFileProblems(matrix, identityId, env = process.env, root = REPOSITORY_ROOT) {
  const identity = matrix.identities.find(item => item.id === identityId);
  if (!identity) return [`Unknown identity ${identityId}.`];
  const variable = identity.credential?.fileVariable;
  if (!variable) return [`${identityId} has no credential file variable.`];
  const file = env[variable];
  if (!file) return [`${variable} is not set.`];
  const resolved = path.resolve(file);
  const relative = path.relative(fs.realpathSync(root), fs.existsSync(resolved) ? fs.realpathSync(resolved) : resolved);
  const problems = [];
  if (!relative.startsWith('..') && !path.isAbsolute(relative))
    problems.push(`${variable} names a file inside the repository; keep credentials outside it.`);
  let stat;
  try { stat = fs.lstatSync(resolved); }
  catch { return [...problems, `${variable} names a file that does not exist.`]; }
  if (!stat.isFile()) problems.push(`${variable} must name a regular file.`);
  if (process.platform !== 'win32') {
    if ((stat.mode & 0o077) !== 0) problems.push(`${variable} is readable by others; run chmod 600 on it.`);
    if (stat.uid !== process.getuid()) problems.push(`${variable} is owned by another user.`);
  }
  if (stat.isFile() && stat.size === 0) problems.push(`${variable} is empty.`);
  return problems;
}

function option(argv, name) {
  const index = argv.indexOf(`--${name}`);
  return index >= 0 ? argv[index + 1] : undefined;
}

export function main(argv, { stdout = process.stdout, stderr = process.stderr, env = process.env } = {}) {
  const [command] = argv;
  const matrix = loadMatrix(option(argv, 'matrix') ?? DEFAULT_MATRIX);
  if (command === 'dry-run') {
    const result = dryRun(matrix);
    if (argv.includes('--json')) stdout.write(JSON.stringify(result, null, 2) + '\n');
    else {
      stdout.write(`Authorization matrix dry run (${matrix.card}): ${result.ok ? 'pass' : 'FAIL'}\n`);
      for (const check of result.checks)
        stdout.write(`  ${check.actual === check.expected ? 'ok  ' : 'FAIL'} ${check.identity.padEnd(24)} ${check.action.padEnd(16)} ${check.resource.padEnd(34)} ${check.actual ? 'allow' : 'deny'}\n`);
      for (const item of [...result.violations, ...result.failures]) stderr.write(`violation: ${item}\n`);
    }
    return result.ok ? 0 : 1;
  }
  if (command === 'authorize') {
    const identity = option(argv, 'identity');
    const paths = (option(argv, 'paths') ?? '').split(',').filter(Boolean);
    if (!identity || paths.length === 0) { stderr.write('authorize needs --identity and --paths.\n'); return 2; }
    const refused = refusedPaths(matrix, identity, paths);
    if (refused.length) { stderr.write(`${identity} may not write: ${refused.join(', ')}\n`); return 1; }
    stdout.write(`${identity} may write ${paths.length} path(s).\n`);
    return 0;
  }
  if (command === 'credential') {
    const identity = option(argv, 'identity');
    if (!identity) { stderr.write('credential needs --identity.\n'); return 2; }
    const problems = credentialFileProblems(matrix, identity, env);
    for (const problem of problems) stderr.write(`${problem}\n`);
    if (problems.length === 0) stdout.write(`${identity}: credential file is owner-only and outside the repository.\n`);
    return problems.length ? 1 : 0;
  }
  stderr.write('Usage: authorization-matrix.mjs dry-run [--json] | authorize --identity <id> --paths <list> | credential --identity <id>\n');
  return 2;
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url))
  process.exitCode = main(process.argv.slice(2));
