import { aroundAll, aroundEach, expect } from 'vitest';
import { captureStorageKeys, routePreferenceKeys } from './testing/browser-storage';

// Non-isolated workers share routing preferences across otherwise unrelated specs.
function assertRestored(restore: () => string[], owner: string): void {
  const leaked = restore();
  if (leaked.length > 0) {
    throw new Error(`${owner} leaked localStorage keys ${leaked.join(', ')}. Restore them in the owning fixture.`);
  }
}

const restoreFile = captureStorageKeys(localStorage, routePreferenceKeys);

aroundEach(async (runTest, { task }) => {
  const restore = captureStorageKeys(localStorage, routePreferenceKeys);
  try {
    await runTest();
  } finally {
    assertRestored(restore, task.name);
  }
});

// Check writes that occurred outside individual test lifetimes as well.
aroundAll(async runSuite => {
  try {
    await runSuite();
  } finally {
    assertRestored(restoreFile, expect.getState().testPath ?? 'Spec file');
  }
});
