import { afterEach, describe, expect, it } from 'vitest';
import { parseStudioRoute, replaceTaskPaneRoute } from './studio-route';
import { EMPTY_CODE_LOCATION, readTaskCodeLocation, withTaskCodeLocation, type TaskCodeLocation } from './task-code-route';
import { codeTailOfTask } from './task-detail-pane';
import { routeSegmentOf } from './url-hash.util';

const at = (change: Partial<TaskCodeLocation>): TaskCodeLocation => ({ ...EMPTY_CODE_LOCATION, ...change });

describe('task code route', () => {
  afterEach(() => history.replaceState(null, '', location.pathname));

  it.each<[string, TaskCodeLocation]>([
    ['#/tasks/AGT-1/code/files/src/a%20b.ts?line=42', at({ path: 'src/a b.ts', line: { side: 'new', number: 42 } })],
    ['#/tasks/AGT-1/code/files/src/a.ts?line=old-7&show=whole&commit=abcdef1',
      at({ path: 'src/a.ts', line: { side: 'old', number: 7 }, mode: 'whole', commit: 'abcdef1' })],
    ['#/tasks/AGT-1/code/files', EMPTY_CODE_LOCATION],
    ['#/tasks/AGT-1/code/files/src/a.cs?part=server%2Fbackend%2FGit', at({ path: 'src/a.cs', part: 'server/backend/Git' })],
    ['#/tasks/AGT-1/code/commits', at({ view: 'commits' })],
    ['#/tasks/AGT-1/code/structure', at({ view: 'structure' })],
  ])('reads and writes %s', (hash, expected) => {
    expect(readTaskCodeLocation(hash)).toEqual(expected);
    expect(withTaskCodeLocation('#/tasks/AGT-1/code', expected)).toBe(hash);
    expect(parseStudioRoute(hash)).toEqual({ kind: 'task', reference: 'AGT-1', pane: 'code', subTab: null });
  });

  it('keeps filters beside the route and names of files with reserved characters', () => {
    const wanted = at({ path: 'src/a&b#c?d.ts', line: { side: 'new', number: 3 } });
    const hash = withTaskCodeLocation('#/tasks/AGT-1/code&filters=x', wanted)!;
    expect(hash.endsWith('&filters=x')).toBe(true);
    expect(readTaskCodeLocation(hash)).toEqual(wanted);
  });

  it('drops a line, a mode and a commit it does not know', () => {
    expect(readTaskCodeLocation('#/tasks/AGT-1/code/files/a.ts?line=0&show=all&commit=main')).toEqual(at({ path: 'a.ts' }));
    expect(readTaskCodeLocation('#/tasks/AGT-1/tests')).toEqual(EMPTY_CODE_LOCATION);
    expect(withTaskCodeLocation('#/projects/PROJ-1', EMPTY_CODE_LOCATION)).toBeNull();
  });

  it('accepts an address below the code pane only', () => {
    for (const hash of ['#/tasks/AGT-1/tests/files', '#/tasks/AGT-1/code/other', '#/tasks/AGT-1/code/commits/x', '#/tasks/AGT-1/code/structure/x']) {
      expect(parseStudioRoute(hash)).toBeNull();
    }
    expect(codeTailOfTask('/tasks/agt-1/code/files/a.ts?line=2', 'AGT-1')).toBe('/files/a.ts?line=2');
    expect(codeTailOfTask('/tasks/AGT-1/code/structure', 'AGT-1')).toBe('/structure');
    expect(codeTailOfTask('/tasks/AGT-2/code/files/a.ts', 'AGT-1')).toBe('');
  });

  it('keeps the file while the code pane stays and drops it for another pane', () => {
    location.hash = '#/tasks/AGT-1/code/files/a.ts?line=2';
    replaceTaskPaneRoute('AGT-1', 'code');
    expect(routeSegmentOf(location.hash)).toBe('/tasks/AGT-1/code/files/a.ts?line=2');
    replaceTaskPaneRoute('AGT-1', 'tests');
    expect(location.hash).toBe('#/tasks/AGT-1/tests');
  });
});
