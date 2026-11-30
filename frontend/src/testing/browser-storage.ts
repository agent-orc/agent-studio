import { CLI_TYPES } from '../app/models/task.model';

export const routePreferenceKeys = [
  'defaultCliType',
  ...CLI_TYPES.flatMap(cli => [`defaultModel:${cli}`, `defaultThinkingLevel:${cli}`]),
  'lastCreateWatchPath',
];

export function ensureBrowserStorage(): void {
  const target = globalThis as typeof globalThis & { localStorage?: Storage };
  if (typeof target.localStorage !== 'undefined') return;

  const values = new Map<string, string>();
  const storage: Storage = {
    get length() {
      return values.size;
    },
    clear() {
      values.clear();
    },
    getItem(key: string) {
      return values.has(key) ? values.get(key)! : null;
    },
    key(index: number) {
      return [...values.keys()][index] ?? null;
    },
    removeItem(key: string) {
      values.delete(key);
    },
    setItem(key: string, value: string) {
      values.set(key, String(value));
    },
  };

  Object.defineProperty(target, 'localStorage', {
    configurable: true,
    value: storage,
  });
}

/** Capture both existing values and absent keys before a fixture changes them. */
export function captureStorageKeys(storage: Storage, keys: readonly string[]): () => string[] {
  const original = new Map(keys.map(key => [key, storage.getItem(key)]));
  return () => {
    const changed: string[] = [];
    for (const [key, value] of original) {
      if (storage.getItem(key) === value) continue;
      changed.push(key);
      if (value === null) storage.removeItem(key);
      else storage.setItem(key, value);
    }
    return changed;
  };
}

export async function withStorageValues(
  storage: Storage,
  values: Readonly<Record<string, string | null>>,
  run: () => Promise<void>,
): Promise<void> {
  const restore = captureStorageKeys(storage, Object.keys(values));
  try {
    for (const [key, value] of Object.entries(values)) {
      if (value === null) storage.removeItem(key);
      else storage.setItem(key, value);
    }
    await run();
  } finally {
    restore();
  }
}
