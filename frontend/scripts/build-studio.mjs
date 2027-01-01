import { execFileSync, spawnSync } from 'node:child_process';
import { cpSync, rmSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import path from 'node:path';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const frontend = path.join(root, 'frontend');
let sha = null;
try {
  const head = execFileSync('git', ['rev-parse', 'HEAD'], {
    cwd: root, encoding: 'utf8', windowsHide: true,
  }).trim();
  if (/^[0-9a-f]{40}$/.test(head)) sha = head;
} catch (error) {
  console.warn('Build commit identity unavailable:', error.message);
}

const cli = path.join(frontend, 'node_modules', '@angular', 'cli', 'bin', 'ng.js');
const ng = args => spawnSync(process.execPath, [cli, 'build', ...args], {
  cwd: frontend, stdio: 'inherit', windowsHide: true,
});

let result = ng(['frontend', '--define', `STUDIO_BUILD_SHA=${JSON.stringify(sha)}`, ...process.argv.slice(2)]);
if (result.error) throw result.error;
if (result.status === 0) {
  // AGT-5022: the Style system sidebar item opens the component catalogue,
  // served by the Studio from /catalogue/ next to the app.
  result = ng(['studio-ui-catalogue', '--base-href', '/catalogue/']);
  if (result.error) throw result.error;
  if (result.status === 0) {
    const target = path.join(frontend, 'dist', 'frontend', 'browser', 'catalogue');
    rmSync(target, { recursive: true, force: true });
    cpSync(path.join(frontend, 'dist', 'studio-ui-catalogue', 'browser'), target, { recursive: true });
  }
}
process.exitCode = result.status ?? 1;
