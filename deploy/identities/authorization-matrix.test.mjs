// Run: node --test deploy/identities/authorization-matrix.test.mjs
//
// AGT-5031 acceptance: the dry-run authorization matrix proves DEV identities
// cannot write a PROD repository, claim PROD work, write clusters/prod/ or
// change the active PROD release digest, and covers registry push and pull.
// The mutation cases show the dry run fails when a grant breaks a rule.
import { after, test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import {
  credentialFileProblems, dryRun, isAllowed, loadMatrix, refusedPaths, selectIdentities,
} from './authorization-matrix.mjs';

const script = fileURLToPath(new URL('./authorization-matrix.mjs', import.meta.url));
const folders = [];
after(() => { for (const folder of folders) fs.rmSync(folder, { recursive: true, force: true }); });

const fresh = () => structuredClone(loadMatrix());
const grant = (matrix, id, action, resource) =>
  matrix.identities.find(identity => identity.id === id).grants.push({ action, resource });

test('the checked-in matrix passes its dry run', () => {
  const result = dryRun(loadMatrix());
  assert.deepEqual(result.violations, []);
  assert.deepEqual(result.failures, []);
  assert.ok(result.ok);
});

test('no DEV identity can write a PROD repository, claim PROD work, write clusters/prod/ or switch the PROD release', () => {
  const matrix = loadMatrix();
  const dev = selectIdentities(matrix, 'environment:dev');
  assert.ok(dev.length >= 8, 'every DEV identity kind is in the matrix');
  for (const identity of dev)
    for (const [action, resource] of [
      ['repository.write', 'github:prod-repositories'],
      ['work.claim', 'work:prod'],
      ['envrepo.write', 'envrepo:clusters/prod'],
      ['release.switch', 'envrepo:clusters/prod'],
    ])
      assert.equal(isAllowed(matrix, identity.id, action, resource), false, `${identity.id} ${action} ${resource}`);
  // The full table holds no allowed write from DEV onto a PROD resource.
  const crossing = dryRun(matrix).table.filter(row => row.environment === 'dev'
    && row.resourceEnvironment === 'prod' && row.allowed);
  assert.deepEqual(crossing, []);
});

test('registry: the release build pushes only, each cluster pulls read-only', () => {
  const matrix = loadMatrix();
  assert.ok(isAllowed(matrix, 'studio-release-builder', 'registry.push', 'registry:studio-images'));
  assert.ok(!isAllowed(matrix, 'studio-release-builder', 'registry.pull', 'registry:studio-images'));
  for (const puller of ['studio-dev-puller', 'studio-prod-puller']) {
    assert.ok(isAllowed(matrix, puller, 'registry.pull', 'registry:studio-images'));
    assert.ok(!isAllowed(matrix, puller, 'registry.push', 'registry:studio-images'));
  }
});

for (const [name, mutate, message] of [
  ['a DEV runner granted PROD repository write', m => grant(m, 'dev-coding-runner', 'repository.write', 'github:prod-repositories'), /dev-coding-runner \(dev\) holds repository.write/],
  ['the DEV deployer granted clusters/prod/', m => grant(m, 'studio-dev-deployer', 'envrepo.write', 'envrepo:clusters/prod'), /approved promotion/],
  ['a DEV runner granted PROD work', m => grant(m, 'dev-review-runner', 'work.claim', 'work:prod'), /dev-review-runner \(dev\) holds work.claim/],
  ['a puller granted push', m => grant(m, 'studio-dev-puller', 'registry.push', 'registry:studio-images'), /only studio-release-builder pushes/],
  ['the release builder granted pull', m => grant(m, 'studio-release-builder', 'registry.pull', 'registry:studio-images'), /push access only/],
  ['a review role granted write', m => grant(m, 'prod-review-runner', 'repository.write', 'github:prod-repositories'), /review roles only read/],
  ['a DEV runner enrolled at PROD', m => { m.identities.find(i => i.id === 'dev-coding-runner').enrolledAt = 'prod'; }, /enrolls only at its own installation/],
  ['a secret in the matrix', m => { m.identities.find(i => i.id === 'studio-dev-puller').credential.token = 'placeholder'; }, /never holds secrets/],
  ['a shared meter label', m => { m.environments.dev.meterLabel = m.environments.prod.meterLabel; }, /meter labels are shared/],
  ['the DEV App calling back to PROD', m => { m.identities.find(i => i.id === 'agt-dev-github-app').credential.callback = 'https://studio.example.test/github-app/callback'; }, /own installation's origin/],
]) {
  test(`the dry run fails for ${name}`, () => {
    const matrix = fresh();
    mutate(matrix);
    const result = dryRun(matrix);
    assert.equal(result.ok, false);
    assert.match(result.violations.join('\n'), message);
  });
}

test('an expectation that no longer holds fails the dry run', () => {
  const matrix = fresh();
  matrix.identities.find(identity => identity.id === 'studio-dev-deployer').grants = [];
  const result = dryRun(matrix);
  assert.equal(result.ok, false);
  assert.match(result.failures.join('\n'), /studio-dev-deployer envrepo.write envrepo:clusters\/dev: denied, expected allowed/);
});

test('authorize lets the DEV deployer write only clusters/dev/', () => {
  const matrix = loadMatrix();
  assert.deepEqual(refusedPaths(matrix, 'studio-dev-deployer', ['clusters/dev/studio/release.yaml']), []);
  assert.deepEqual(refusedPaths(matrix, 'studio-dev-deployer',
    ['clusters/dev/a.yaml', 'clusters/prod/studio/release.yaml', 'clusters/dev/../prod/x.yaml', '../x']),
  ['clusters/prod/studio/release.yaml', 'clusters/dev/../prod/x.yaml', '../x']);
  assert.deepEqual(refusedPaths(matrix, 'prod-approved-promotion', ['clusters/prod/studio/release.yaml']), []);

  const run = args => spawnSync(process.execPath, [script, ...args], { encoding: 'utf8' });
  assert.equal(run(['authorize', '--identity', 'studio-dev-deployer', '--paths', 'clusters/dev/studio/release.yaml']).status, 0);
  const refused = run(['authorize', '--identity', 'studio-dev-deployer', '--paths', 'clusters/prod/studio/release.yaml']);
  assert.equal(refused.status, 1);
  assert.match(refused.stderr, /may not write: clusters\/prod\/studio\/release.yaml/);
  const dry = run(['dry-run', '--json']);
  assert.equal(dry.status, 0, dry.stderr);
  assert.equal(JSON.parse(dry.stdout).ok, true);
});

test('credential checks the named file is owner-only and outside the repository, without reading it', {
  skip: process.platform === 'win32' && 'POSIX mode bits',
}, () => {
  const matrix = loadMatrix();
  const folder = fs.mkdtempSync(path.join(os.tmpdir(), 'agt-5031-credential-'));
  folders.push(folder);
  const file = path.join(folder, 'registry-token');
  fs.writeFileSync(file, 'placeholder\n', { mode: 0o600 });
  assert.deepEqual(credentialFileProblems(matrix, 'studio-dev-puller', { STUDIO_REGISTRY_TOKEN_FILE: file }), []);
  fs.chmodSync(file, 0o644);
  assert.match(credentialFileProblems(matrix, 'studio-dev-puller', { STUDIO_REGISTRY_TOKEN_FILE: file }).join(), /readable by others/);
  assert.match(credentialFileProblems(matrix, 'studio-dev-deployer', {}).join(), /STUDIO_ENV_REPO_KEY_FILE is not set/);
  const inside = fileURLToPath(new URL('./authorization-matrix.json', import.meta.url));
  assert.match(credentialFileProblems(matrix, 'studio-dev-deployer', { STUDIO_ENV_REPO_KEY_FILE: inside }).join(), /inside the repository/);
});
