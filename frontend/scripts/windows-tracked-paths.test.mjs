import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import test from 'node:test';

const invalidCharacter = /[<>:"\\|?*\x00-\x1f]/;
const reservedDevice = /^(?:con|prn|aux|nul|com[1-9¹²³]|lpt[1-9¹²³]|conin\$|conout\$)(?: *\.|$)/i;
const invalidWindowsPath = file => file.split('/').some(part =>
  invalidCharacter.test(part) || /[. ]$/.test(part) || reservedDevice.test(part));

test('Windows path validation detects invalid characters, suffixes and device names in each component', () => {
  for (const file of ['frontend/C:/Projects/image.png', 'dir/back\\slash', 'dir/aux.txt', 'LPT²/file',
    'dir/COM1 .txt', 'dir/PRN/x', 'dir/name./file', 'dir/trailing-space ', 'dir/what?'])
    assert.ok(invalidWindowsPath(file), JSON.stringify(file));
  for (const file of ['dir/console.txt', 'dir/COM10.txt', 'dir/auxiliary/image.png', 'dir/.config'])
    assert.ok(!invalidWindowsPath(file), JSON.stringify(file));
});

test('all tracked paths can be checked out on Windows', () => {
  const files = execFileSync('git', ['ls-files', '-z'], {
    cwd: new URL('../..', import.meta.url), encoding: 'utf8', windowsHide: true, maxBuffer: 16 * 1024 * 1024,
  }).split('\0');
  const invalid = files.filter(invalidWindowsPath);
  assert.equal(invalid.length, 0, `Invalid Windows paths:\n${invalid.map(file => JSON.stringify(file)).join('\n')}`);
});
