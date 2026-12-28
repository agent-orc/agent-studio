import { aroundAll, expect } from 'vitest';

// All spec files in a worker share one page (isolate: false). The Coding Agent
// Chat tooltip only hides its element, so without this cleanup a later spec
// file would find it. The hook wraps the file's own hooks and also runs when
// one of them fails. The printed line names the file whose spec should remove
// its tooltip itself.
aroundAll(async runSuite => {
  try {
    await runSuite();
  } finally {
    const leftovers = document.querySelectorAll('body > [role="tooltip"]');
    for (const leftover of leftovers) leftover.remove();
    if (leftovers.length > 0) {
      console.info(`[overlay-cleanup] ${expect.getState().testPath ?? 'spec file'}: removed ${leftovers.length} leftover tooltip element(s)`);
    }
  }
});
