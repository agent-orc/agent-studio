import { execFileSync } from 'node:child_process';
import fs from 'node:fs';

export function grantReadToOthers(file, sid = 'S-1-5-32-545') {
  if (process.platform === 'win32') {
    execFileSync('icacls.exe', [file, '/grant', `*${sid}:(R)`], { windowsHide: true });
  } else fs.chmodSync(file, 0o644);
}
