// The running build of the warm copy. quick-warm.sh starts it and is its only client.
//
// It keeps the builder of frontend/scripts/build-studio.mjs in watch mode on one
// worktree and answers one request at a time:
//   request.json       { id, commit }              written by the client
//   answers/<id>       the result, then a message  written here
//   sites/<id>/        the files of a passed build written here
//   ready              the commit of the worktree  written here
// `result` is passed, failed (an error in the code) or packages (the commit needs
// another copy). If the build program itself fails, this process ends.
import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync, renameSync, writeFileSync } from 'node:fs';
import { cp, mkdir, rm, writeFile } from 'node:fs/promises';
import { createRequire } from 'node:module';
import path from 'node:path';

const [directory, startCommit] = process.argv.slice(2);
const worktree = path.join(directory, 'worktree');
const frontend = path.join(worktree, 'frontend');
const requestFile = path.join(directory, 'request.json');
/** The constant that build-studio.mjs fills with the commit. */
const BUILD_SHA_NAME = 'STUDIO_BUILD_SHA';

/** The builder reads these once, so a commit with another version of them needs a new copy. */
const BUILD_INPUTS = [
  '.nvmrc', 'frontend/package.json', 'frontend/package-lock.json', 'frontend/.npmrc', 'frontend/angular.json',
  'frontend/ngsw-config.json', 'frontend/tsconfig.json', 'frontend/tsconfig.app.json',
  'frontend/projects/studio-ui-catalogue/tsconfig.app.json',
  'frontend/scripts/build-studio.mjs', 'scripts/quick-warm.sh', 'scripts/quick-warm.mjs',
];
const IDENTITY = 'frontend/src/app/services/build-identity.ts';

const git = (...args) => execFileSync('git', ['-C', worktree, ...args],
  { encoding: 'utf8', maxBuffer: 256 * 1024 * 1024, windowsHide: true });
const inputsOf = commit => git('ls-tree', '-r', commit, '--', ...BUILD_INPUTS);

function writeWhole(name, text) {
  const file = path.join(directory, name);
  writeFileSync(file + '.tmp', text);
  renameSync(file + '.tmp', file);
}

// ---- The two builds of build-studio.mjs, in watch mode. ----

class RunningBuild {
  constructor(project, options, folder) {
    Object.assign(this, { project, options, folder, log: [], waiting: null });
  }

  /** The next result, with what the builder said about it. */
  next() {
    this.log = [];
    return new Promise(resolve => { this.waiting = resolve; });
  }
}

const builds = [
  new RunningBuild('frontend', {}, ''),
  new RunningBuild('studio-ui-catalogue', { baseHref: '/catalogue/' }, 'catalogue'),
];
const watchers = new Set();

/**
 * Names the changed files to the builder. A file watcher could see a checkout in
 * two parts and then build a state that belongs to no commit.
 */
function replaceFileWatcher(buildPackage) {
  const module = createRequire(import.meta.url)(path.join(buildPackage, 'src', 'tools', 'esbuild', 'watcher.js'));
  if (typeof module.createWatcher !== 'function' || typeof module.ChangedFiles !== 'function')
    throw new Error('This version of @angular/build has another file watcher.');
  module.createWatcher = () => {
    const changes = [];
    let wake = () => {};
    const watcher = {
      [Symbol.asyncIterator]() { return this; },
      async next() {
        while (changes.length === 0) await new Promise(resolve => { wake = resolve; });
        return { value: changes.shift(), done: false };
      },
      add() {}, remove() {}, async close() {},
      change(modified, removed) {
        const value = new module.ChangedFiles();
        modified.forEach(file => value.modified.add(file));
        removed.forEach(file => value.removed.add(file));
        changes.push(value);
        wake();
      },
    };
    watchers.add(watcher);
    return watcher;
  };
}

async function startBuilds() {
  const angular = createRequire(path.join(frontend, 'package.json'));
  const architectPackage = createRequire(angular.resolve('@angular-devkit/architect'));
  const { Architect, createBuilder } = angular('@angular-devkit/architect');
  const { WorkspaceNodeModulesArchitectHost } = angular('@angular-devkit/architect/node');
  const { workspaces, schema, logging } = architectPackage('@angular-devkit/core');
  const { NodeJsSyncHost } = architectPackage('@angular-devkit/core/node');
  const { buildApplicationInternal } = angular('@angular/build/private');
  replaceFileWatcher(path.dirname(angular.resolve('@angular/build/package.json')));
  process.chdir(frontend);
  const { workspace } = await workspaces.readWorkspace(path.join(frontend, 'angular.json'),
    workspaces.createWorkspaceHost(new NodeJsSyncHost()));
  const registry = new schema.CoreSchemaRegistry();
  registry.addPostTransform(schema.transforms.addUndefinedDefaults);
  const results = [];
  for (const build of builds) {
    const first = build.next();
    const host = new WorkspaceNodeModulesArchitectHost(workspace, frontend);
    // The public builder writes only differences and, after an error in the code,
    // leaves files of the change before. The whole result has every file.
    host.loadBuilder = async () => createBuilder(async function* (options, context) {
      for await (const result of buildApplicationInternal({ ...options, incrementalResults: false }, context)) {
        build.waiting?.({ build, result, log: build.log.join('\n') });
        yield { success: true };
      }
    });
    const logger = new logging.Logger(build.project);
    logger.subscribe(entry => build.log.push(entry.message));
    const run = await new Architect(host, registry).scheduleTarget({ project: build.project, target: 'build' },
      { ...build.options, watch: true, progress: false }, { logger });
    run.output.subscribe({ error: endBroken, complete: () => endBroken(new Error(`The build of ${build.project} ended.`)) });
    // One first build after the other needs less memory than both at once.
    results.push(await first);
  }
  return results;
}

function endBroken(error) {
  console.error(error);
  process.exit(1);
}
const nextResults = () => Promise.all(builds.map(build => build.next()));
const hasErrors = results => results.some(({ result }) => result.kind === 0); // ResultKind.Failure

// ---- The worktree. ----

/**
 * The normal build gets its commit through `--define`, which cannot change while
 * the build runs. Here it stands in the one file that uses it.
 */
function identityOf(commit) {
  const users = git('grep', '-l', '-w', BUILD_SHA_NAME, commit, '--', 'frontend/src', 'frontend/projects').trim();
  const source = git('show', `${commit}:${IDENTITY}`);
  const use = new RegExp(`(?<!declare const )\\b${BUILD_SHA_NAME}\\b`, 'g');
  if (users !== `${commit}:${IDENTITY}` || source.search(use) < 0)
    throw new Error(`${commit} uses ${BUILD_SHA_NAME} in another way.`);
  return source.replace(use, JSON.stringify(commit));
}

/** Moves the worktree to the commit. Returns the files that changed. */
function checkOut(commit) {
  const fields = git('diff', '--name-status', '--no-renames', '-z', current, commit).split('\0');
  const modified = [IDENTITY], removed = [];
  for (let index = 0; index + 1 < fields.length; index += 2)
    (fields[index] === 'D' ? removed : modified).push(fields[index + 1]);
  git('checkout', '--quiet', '--force', '--detach', commit);
  git('clean', '--quiet', '-fd');
  writeFileSync(path.join(worktree, IDENTITY), identityOf(commit));
  current = commit;
  return [modified, removed].map(files => files.map(file => path.join(worktree, file)));
}

async function rebuild(modified, removed = []) {
  const results = nextResults();
  watchers.forEach(watcher => watcher.change(modified, removed));
  return await results;
}

async function writeSite(target, results) {
  for (const { build, result } of results)
    await Promise.all(Object.entries(result.files).map(async ([name, file]) => {
      if (file.type > 1) return; // Not a browser or media file: licences and build facts lie beside the site.
      const destination = path.join(target, build.folder, name);
      await mkdir(path.dirname(destination), { recursive: true });
      if (file.origin === 'memory') await writeFile(destination, file.contents);
      else await cp(file.inputPath, destination);
    }));
}

async function answer({ id, commit }) {
  if (inputsOf(commit) !== inputs) return { result: 'packages', message: '' };
  const results = await rebuild(...checkOut(commit));
  const message = results.map(({ log }) => log.trim()).filter(Boolean).join('\n');
  if (hasErrors(results)) return { result: 'failed', message };
  await writeSite(path.join(directory, 'sites', id), results);
  return { result: 'passed', message };
}

// ---- Start, then one request after the other. ----

let current = startCommit;
process.on('unhandledRejection', endBroken);
const owner = Number(process.env.QUICK_WARM_OWNER_PID);
if (owner) setInterval(() => {
  try { process.kill(owner, 0); } catch { process.exit(0); }
}, 1000);

const inputs = inputsOf(current);
checkOut(current);
const results = await startBuilds();
if (hasErrors(results)) endBroken(new Error(results.map(({ log }) => log).join('\n')));
// The first change after the start takes much longer than the others. The copy
// makes it itself and takes it back before it reports ready.
const identity = path.join(worktree, IDENTITY);
const content = readFileSync(identity, 'utf8');
for (const text of [content + '\nexport const quickWarmFirstChange = true;\n', content]) {
  const started = Date.now();
  writeFileSync(identity, text);
  if (hasErrors(await rebuild([identity]))) endBroken(new Error('The first change could not be built.'));
  console.log(`internal change ${Date.now() - started} ms`);
}
writeWhole('ready', current);
console.log(`ready ${current}`);

for (;;) {
  await new Promise(resolve => setTimeout(resolve, 100));
  if (!existsSync(requestFile)) continue;
  const request = JSON.parse(readFileSync(requestFile, 'utf8'));
  const started = Date.now();
  for (const folder of ['sites', 'answers']) {
    await rm(path.join(directory, folder), { recursive: true, force: true });
    await mkdir(path.join(directory, folder));
  }
  const reply = await answer(request);
  console.log(`${request.commit} ${reply.result} ${Date.now() - started} ms`);
  writeWhole(`answers/${request.id}`, `${reply.result}\n${reply.message}`);
  writeWhole('ready', current);
  await rm(requestFile);
}
