import { describe, expect, it } from 'vitest';
import { defaultExecutionLocation, isBranchName, repositoryKey } from './onboard-project.model';

describe('onboard project model', () => {
  it('sees one repository behind the spellings of its URL', () => {
    for (const url of ['https://github.com/Acme/Site.git', 'https://github.com/acme/site/', 'https://user@github.com/acme/site'])
      expect(repositoryKey(url)).toBe('github.com/acme/site');
  });

  it('takes the runner of the workspace, then of the installation, then what is free', () => {
    const settings = { a: { executionLocation: 'gone' }, b: { executionLocation: 'one' }, c: { executionLocation: 'two' }, d: { executionLocation: 'two' } };
    const choose = (available: string[], workspaceProjects: string[]) => defaultExecutionLocation({ available, workspaceProjects, settings });
    expect(choose(['local', 'one', 'two'], ['a', 'b'])).toBe('one');
    expect(choose(['local', 'one', 'two'], ['a'])).toBe('two');
    expect(choose(['local', 'three'], [])).toBe('local');
    expect(choose(['three'], [])).toBe('three');
    expect(choose([], ['b'])).toBe('');
  });

  it('accepts branch names Git accepts', () => {
    expect(['main', 'release/2026.1', 'feature-x'].every(isBranchName)).toBe(true);
    expect(['a b', 'a..b', '-x', 'x/', 'x.lock', 'https://x', 'a~1'].some(isBranchName)).toBe(false);
  });
});
