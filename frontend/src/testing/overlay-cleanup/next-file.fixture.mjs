import { expect, it } from 'vitest';

// Read while the file is imported, before any hook of this file can run.
const tooltipsAtStart = document.querySelectorAll('[role="tooltip"]').length;

it('starts on a page without a tooltip from the previous file', () => {
  expect(tooltipsAtStart).toBe(0);
});
