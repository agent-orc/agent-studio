import { describe, expect, it } from 'vitest';
import type { GitFileChange } from '../../../git';
import { areaCounts, codeAreaOf, fileMark, filterFiles, firstFileToOpen, previewKindOf } from './code-files.model';

const file = (path: string, added = 1, status = 'M'): GitFileChange => ({ path, status, added, removed: 0 });

describe('code files', () => {
  it.each([
    ['frontend/src/app/card.ts', 'interface'], ['site/index.html', 'interface'],
    ['backend/Features/Tasks/TaskGitEndpoints.cs', 'server'], ['scripts/check.py', 'server'],
    ['frontend/src/app/card.spec.ts', 'tests'], ['backend.Tests/GitFacts/CardTests.cs', 'tests'], ['frontend/e2e/card.ts', 'tests'],
    ['docs/start/README.md', 'documents'], ['AGENTS.md', 'documents'], ['logo.png', 'other'], ['.editorconfig', 'other'],
  ])('puts %s into %s', (path, area) => expect(codeAreaOf(path)).toBe(area));

  it('opens the changed source file with the most added lines, whatever the order of the list', () => {
    const files = [
      file('package-lock.json', 9000), file('docs/guide.md', 800), file('src/card.spec.ts', 700),
      file('src/old.ts', 600, 'D'), file('src/b.ts', 40), file('src/a.ts', 40), file('logo.png', 0),
    ];
    expect(firstFileToOpen(files)).toBe('src/a.ts');
    expect(firstFileToOpen([...files].reverse())).toBe('src/a.ts');
    expect(firstFileToOpen(files.filter(entry => !/src\/[ab]/.test(entry.path)))).toBe('logo.png');
    expect(firstFileToOpen([file('docs/guide.md', 800), file('src/card.spec.ts', 7)])).toBe('src/card.spec.ts');
    expect(firstFileToOpen([])).toBeNull();
  });

  it('names new, deleted and moved files and leaves an edited one without a mark', () => {
    expect(['A', '??', 'D', 'R100', 'M', ' M'].map(status => fileMark({ status })))
      .toEqual(['new', 'new', 'deleted', 'moved', null, null]);
  });

  it('finds files by every word of the search inside the chosen area', () => {
    const files = [file('frontend/git-pane/pane.ts'), file('frontend/git-pane/pane.spec.ts'), file('backend/Pane.cs')];
    const paths = (query: string, area: Parameters<typeof filterFiles>[2] = null) =>
      filterFiles(files, query, area).map(entry => entry.path);
    expect(paths('PANE git')).toEqual(['frontend/git-pane/pane.ts', 'frontend/git-pane/pane.spec.ts']);
    expect(paths('pane', 'server')).toEqual(['backend/Pane.cs']);
    expect(paths('  ')).toHaveLength(3);
    expect(paths('nothing')).toEqual([]);
    expect(areaCounts(files)).toEqual({ interface: 1, server: 1, tests: 1, documents: 0, other: 0 });
  });

  it('offers a preview for Markdown and HTML only', () => {
    expect(['README.md', 'docs/guide.markdown', 'DIR/File.HTML', 'page.htm', 'src/app.ts', 'LICENSE', null].map(previewKindOf))
      .toEqual(['markdown', 'markdown', 'html', 'html', null, null, null]);
  });
});
