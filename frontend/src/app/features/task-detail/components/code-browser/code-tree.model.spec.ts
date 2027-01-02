import { describe, expect, it } from 'vitest';
import { buildCodeTree, filesInTreeOrder, visibleTreeRows } from './code-tree.model';

const tree = buildCodeTree(['README.md', 'src/app/core/b.ts', 'src/app/core/a.ts', 'src/app/main.ts', 'docs/start/guide/x.md']
  .map(path => ({ path, status: path === 'README.md' ? 'A' : 'M', added: 1, removed: 0 })));

describe('code tree', () => {
  it('joins folders that hold one folder only, and puts folders before files', () => {
    expect(visibleTreeRows(tree, new Set()).map(row => [row.depth, row.label])).toEqual([
      [0, 'docs/start/guide'], [1, 'x.md'], [0, 'src/app'], [1, 'core'], [2, 'a.ts'], [2, 'b.ts'], [1, 'main.ts'], [0, 'README.md'],
    ]);
    expect(tree.at(-1)?.mark).toBe('new');
  });

  it('hides the rows of a closed folder but keeps the order of all files', () => {
    expect(visibleTreeRows(tree, new Set(['src/app'])).map(row => row.label)).toEqual(['docs/start/guide', 'x.md', 'src/app', 'README.md']);
    expect(filesInTreeOrder(tree)).toEqual([
      'docs/start/guide/x.md', 'src/app/core/a.ts', 'src/app/core/b.ts', 'src/app/main.ts', 'README.md']);
  });
});
