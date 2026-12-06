import { describe, expect, it } from 'vitest';
import { withStorageValues } from './browser-storage';

describe('Browser storage guard', () => {
  it.fails('rejects an unowned persistent preference write', () => {
    const key = 'defaultModel:codex';
    localStorage.setItem(key, `${localStorage.getItem(key) ?? ''}unowned`);
  });

  it('accepts scoped restoration after a failed operation', async () => {
    const modelKey = 'defaultModel:codex';
    const thinkingKey = 'defaultThinkingLevel:codex';
    await withStorageValues(localStorage, { [modelKey]: 'before', [thinkingKey]: null }, async () => {
      await expect(withStorageValues(localStorage, { [modelKey]: null, [thinkingKey]: 'high' }, async () => {
        expect(localStorage.getItem(modelKey)).toBeNull();
        expect(localStorage.getItem(thinkingKey)).toBe('high');
        throw new Error('Fixture operation failed');
      })).rejects.toThrow('Fixture operation failed');

      expect(localStorage.getItem(modelKey)).toBe('before');
      expect(localStorage.getItem(thinkingKey)).toBeNull();
    });
  });
});
