import { aroundEach } from 'vitest';

// All spec files in a worker share one page (isolate: false), and boot code reads
// its route and board filters from the address. Every test therefore starts on the
// plain test page. This wraps the hooks of the spec file, so an address that a spec
// sets in its own beforeEach or aroundEach stays. It dispatches no hashchange.
const testPagePath = window.location.pathname;

function resetAddress(): void {
  history.replaceState(null, '', testPagePath);
}

aroundEach(async runTest => {
  resetAddress();
  try {
    await runTest();
  } finally {
    // The next spec file reads the path of the test page when this file loads again.
    resetAddress();
  }
});
