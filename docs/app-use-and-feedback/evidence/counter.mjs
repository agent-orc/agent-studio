// Prototype of the use counter described in ../index.html. Evidence only, not product code.
// Seven overlapping windows: each day opens a window with its own random key, and each window
// lives for seven days. When a window ends, its key and all its hashes are deleted.
import { createHmac, randomBytes } from 'node:crypto';

const BOT = /bot|crawl|spider|slurp|preview|monitor|curl|wget|python|headless/i;

export function visit(line, { healthPath = '/healthz', success = null, allowHeadless = false } = {}) {
  const { request, status } = JSON.parse(line);
  const agent = request.headers?.['User-Agent']?.[0] ?? '';
  const path = request.uri.split('?')[0];
  if (path === healthPath || status >= 400 || !agent) return null;
  if (BOT.test(allowHeadless ? agent.replace(/headless/i, '') : agent)) return null;
  return {
    ip: request.client_ip, agent,
    success: Boolean(success && request.method === success.method && path === success.path),
  };
}

export class UseCounter {
  #windows = new Map(); // first day -> { key, seen: Map<hash, day bitmask> }
  #success = new Map(); // day -> count
  add(day, app, { ip, agent, success }) {
    if (!this.#windows.has(day)) this.#windows.set(day, { key: randomBytes(32), seen: new Map() });
    for (const first of this.#windows.keys()) if (first <= day - 7) this.#windows.delete(first);
    for (const [first, { key, seen }] of this.#windows) {
      const id = createHmac('sha256', key).update(`${app}\0${ip}\0${agent}`).digest().subarray(0, 12).toString('base64');
      seen.set(id, (seen.get(id) ?? 0) | (1 << (day - first)));
    }
    if (success) this.#success.set(day, (this.#success.get(day) ?? 0) + 1);
  }
  /** Values of the seven days that end with `day`; null while the window is not complete. */
  read(day) {
    const window = this.#windows.get(day - 6);
    if (!window) return null;
    let returning = 0;
    for (const mask of window.seen.values()) if (mask & (mask - 1)) returning++;
    let success = 0;
    for (let d = day - 6; d <= day; d++) success += this.#success.get(d) ?? 0;
    return { visitors: window.seen.size, returning, success };
  }
  state() { return JSON.stringify([...this.#windows].map(([first, w]) => [first, [...w.seen]])); }
}
