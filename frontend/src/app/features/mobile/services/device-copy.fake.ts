import type { DeviceCopy, DeviceCopyKey, OpenedKind } from './device-copy.store';

/** `DeviceCopyStore` in memory for unit specs; `e2e/mobile/mobile-offline.spec.ts` covers the real storage. */
export class FakeDeviceCopy {
  readonly entries = new Map<string, DeviceCopy<unknown>>();
  readonly calls: string[] = [];
  remembered: unknown = null;

  restore = () => Promise.resolve(this.remembered);
  claim = (person: string) => { this.calls.push(`claim ${person}`); return Promise.resolve(); };
  clear = () => { this.calls.push('clear'); this.entries.clear(); return Promise.resolve(); };
  read = (key: DeviceCopyKey) => Promise.resolve(this.entries.get(key) ?? null);
  write = (key: DeviceCopyKey, value: unknown, at = Date.now()) => {
    this.entries.set(key, structuredClone({ at, value }));
    return Promise.resolve();
  };
  remove = (key: DeviceCopyKey) => { this.entries.delete(key); return Promise.resolve(); };
  readOpened = (kind: OpenedKind, key: string) => Promise.resolve(this.entries.get(`${kind}:${key}`) ?? null);
  writeOpened = (kind: OpenedKind, key: string, value: unknown) => {
    this.entries.set(`${kind}:${key}`, structuredClone({ at: Date.now(), value }));
    return Promise.resolve();
  };
  removeOpened = (kind: OpenedKind, key: string) => { this.entries.delete(`${kind}:${key}`); return Promise.resolve(); };
}
