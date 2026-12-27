import { expect, test, type Page, type Request } from '@playwright/test';
import { execFile } from 'node:child_process';
import { cpSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, realpathSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { cp } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { promisify } from 'node:util';
import { openSidebarItem, viewTitle } from '../helpers/studio-nav';

/**
 * An open tab survives a version switch and a way back (AGT-5501).
 *
 * The retention steps are the ones of deploy/compose/scripts/studio-deploy,
 * against a docker stand-in that copies a bundle directory. The served
 * directory is what Caddyfile.frontend resolves: the current version first,
 * then the retained files. scripts/monolith-networked-edge.test.sh covers that
 * file in real Caddy.
 */
const frontendRoot = path.resolve(__dirname, '../..');
const repoRoot = path.resolve(frontendRoot, '..');
const hashed = /-([A-Z2-7]{8})(?=(?:\.[a-z0-9]+)+$)/;
const first = '1'.repeat(64);
const second = '2'.repeat(64);

const retain = `
import runpy, sys
from pathlib import Path
script, root, caddyfile, live, target = sys.argv[1:]
Installation = runpy.run_path(script)["Installation"]
driver = Installation.__new__(Installation)
driver.base_images = {"frontend": "sha256:" + live}
driver.ids = {"web": "sha256:" + target}
note = driver.retain_web_assets({"frontend": {"volumes": [
    {"type": "bind", "source": str(Path(root) / "files"), "target": "/srv/retained", "read_only": True},
    {"type": "bind", "source": caddyfile, "target": "/etc/caddy/Caddyfile", "read_only": True}]}})
assert note is None, note
driver.retain_web_assets.__globals__["claim_web_releases"](driver.web_root, driver.web_releases)
assert driver.prune_after_switch() is None
`;

const docker = `#!/bin/sh
case "$1" in
  create) printf '%s\\n' "\${3#sha256:}" ;;
  cp) cp -R "$BUNDLES/\${2%%:*}/." "$3" ;;
  rm) ;;
  *) exit 64 ;;
esac
`;

const listFiles = (directory: string): string[] => readdirSync(directory, { recursive: true, withFileTypes: true })
  .filter(entry => entry.isFile())
  .map(entry => path.relative(directory, path.join(entry.parentPath, entry.name)));

/** The same app with every content hash changed, as after a build of other sources. */
function buildSecondVersion(source: string, target: string): void {
  const files = listFiles(source);
  const hashes = new Set(files.flatMap(name => hashed.exec(name)?.[1] ?? []));
  const rename = (text: string) => text.replace(/-([A-Z2-7]{8})(?=\.)/g, (match, hash: string) =>
    hashes.has(hash) ? '-' + hash.replace(/./g, char => char === '7' ? 'A' : char === 'Z' ? '2' : String.fromCharCode(char.charCodeAt(0) + 1)) : match);
  for (const name of files) {
    const destination = path.join(target, rename(name));
    mkdirSync(path.dirname(destination), { recursive: true });
    const content = readFileSync(path.join(source, name));
    writeFileSync(destination, /\.(?:js|css|html|json)$/.test(name) ? rename(content.toString('utf8')) : content);
  }
}

test.describe('open tab after a version switch', () => {
  test.skip(process.env.PW_PREBUILT !== '1', 'Needs the prebuilt bundle and backend of npm run e2e');

  let work: string;
  let serving: string;
  let server: { port: number; close: () => Promise<void> };

  const bundle = (version: string) => path.join(work, 'bundles', version);

  // This process also proxies the API of the open tab. A blocking copy or deploy
  // would stall that connection until it times out, so both run asynchronously.

  /** Replace the served version in place, so the API connection of the tab stays up. */
  const serve = async (version: string) => {
    const next = mkdtempSync(path.join(work, 'next-'));
    await cp(path.join(work, 'web-assets/files'), next, { recursive: true });
    await cp(bundle(version), next, { recursive: true });
    renameSync(serving, mkdtempSync(path.join(work, 'gone-')));
    renameSync(next, serving);
  };

  const deploy = (live: string, target: string) => promisify(execFile)('python3', ['-B', '-c', retain,
    path.join(repoRoot, 'deploy/compose/scripts/studio-deploy'), path.join(work, 'web-assets'),
    path.join(repoRoot, 'deploy/compose/monolith-networked/Caddyfile.frontend'), live, target],
  { env: { ...process.env, BUNDLES: path.join(work, 'bundles'), PATH: `${path.join(work, 'bin')}:${process.env.PATH}` } });

  /** Names of all files the tab got, and the wait until none is under way. */
  const trackFiles = (page: Page) => {
    const loaded = new Set<string>();
    const pending = new Set<Request>();
    page.on('request', request => { if (hashed.test(new URL(request.url()).pathname)) pending.add(request); });
    page.on('requestfinished', request => pending.delete(request));
    page.on('requestfailed', request => pending.delete(request));
    page.on('response', response => loaded.add(path.basename(new URL(response.url()).pathname)));
    return { loaded, settled: () => expect.poll(() => pending.size, { message: 'requested parts have arrived' }).toBe(0) };
  };

  const openTab = async (page: Page) => {
    const files = trackFiles(page);
    await page.goto(`http://localhost:${server.port}/`);
    await expect(page.getByTestId('studio-nav-team')).toBeVisible();
    await files.settled();
    return files;
  };

  /** Open areas the tab has not loaded yet; every file must come from its own version. */
  const openNewParts = async (page: Page, { loaded, settled }: ReturnType<typeof trackFiles>, own: string, serves: string) => {
    const before = new Set(loaded);
    const failures: string[] = [];
    const fetched: string[] = [];
    page.on('console', message => { if (message.type() === 'error') failures.push(message.text()); });
    page.on('pageerror', error => failures.push(error.message));
    page.on('requestfailed', request => {
      if (!/^\/(api|hubs)\//.test(new URL(request.url()).pathname)) failures.push(`${request.url()} ${request.failure()?.errorText}`);
    });
    page.on('response', response => {
      const name = path.basename(new URL(response.url()).pathname);
      if (hashed.test(name) && !before.has(name)) {
        fetched.push(name);
        if (!response.ok()) failures.push(`${response.status()} ${name}`);
      }
    });
    for (const [item, title] of [['team', 'Team'], ['delivery', 'Delivery']] as const) {
      const count = fetched.length;
      await openSidebarItem(page, item);
      await expect.poll(() => fetched.length, { message: `${item} loads a new part` }).toBeGreaterThan(count);
      await settled();
      await expect(viewTitle(page)).toContainText(title);
      await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
    }
    const ownFiles = new Set(listFiles(bundle(own)).map(name => path.basename(name)));
    const servedFiles = new Set(listFiles(bundle(serves)).map(name => path.basename(name)));
    expect(fetched.filter(name => !ownFiles.has(name))).toEqual([]);
    expect(fetched.filter(name => servedFiles.has(name)), 'the serving image has none of these parts').toEqual([]);
    expect(failures).toEqual([]);
  };

  test.beforeAll(async () => {
    work = realpathSync(mkdtempSync(path.join(os.tmpdir(), 'open-tab-')));
    serving = path.join(work, 'serving');
    mkdirSync(path.join(work, 'bin'));
    writeFileSync(path.join(work, 'bin/docker'), docker, { mode: 0o755 });
    cpSync(path.join(frontendRoot, 'dist/frontend/browser'), bundle(first), { recursive: true });
    buildSecondVersion(bundle(first), bundle(second));
    cpSync(bundle(first), serving, { recursive: true });
    // The module awaits at its top level, so only a dynamic import can load it.
    const { startFrontendServer } = await import('../../scripts/serve-prebuilt-frontend.mjs');
    server = await startFrontendServer(serving, 0, `http://127.0.0.1:${process.env.PW_E2E_BACKEND_PORT}`);
  });

  test.afterAll(async () => {
    await server?.close();
    if (work) rmSync(work, { recursive: true, force: true });
  });

  test('opens parts it had not loaded, after a switch and after a way back', async ({ page, browser }) => {
    test.setTimeout(120_000);
    const oldTab = await openTab(page);
    await deploy(first, second);
    await serve(second);
    await openNewParts(page, oldTab, first, second);

    // A context of its own: shared storage would reopen the area the first tab left.
    const newContext = await browser.newContext({ serviceWorkers: 'block' });
    const newPage = await newContext.newPage();
    const newTab = await openTab(newPage);
    expect([...newTab.loaded].some(name => hashed.test(name) && !oldTab.loaded.has(name)), 'a new tab gets the new version').toBe(true);
    await serve(first);
    await openNewParts(newPage, newTab, second, first);
    await newContext.close();
  });
});
