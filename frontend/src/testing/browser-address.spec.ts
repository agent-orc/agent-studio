import { afterAll, beforeAll, describe, expect, it, vi } from 'vitest';

describe('Browser address guard', () => {
  const onHashChange = vi.fn();
  beforeAll(() => window.addEventListener('hashchange', onHashChange));
  afterAll(() => window.removeEventListener('hashchange', onHashChange));

  // Both tests check and then leave an address, so either order proves the reset.
  it.each(['first', 'second'])('starts the %s test with an empty address and leaves a filtered one', () => {
    expect(window.location.hash).toBe('');
    expect(window.location.search).toBe('');
    expect(window.location.pathname).toBe('/');
    expect(onHashChange).not.toHaveBeenCalled();

    history.replaceState(null, '', '/left-behind?q=left#/board&filters=integration%3Astalled');
    expect(window.location.hash).toBe('#/board&filters=integration%3Astalled');
  });
});
