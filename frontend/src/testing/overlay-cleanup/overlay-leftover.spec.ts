import { expect, it } from 'vitest';

// Leaves its tooltip behind on purpose. `src/test-overlay-cleanup.ts` must remove
// it before the next spec file in this worker starts, and must name this file.
it('leaves a tooltip on the page for the overlay cleanup', () => {
  const tooltip = document.createElement('div');
  tooltip.className = 'cac-tooltip';
  tooltip.setAttribute('role', 'tooltip');
  document.body.append(tooltip);

  expect(tooltip.isConnected).toBe(true);
});
