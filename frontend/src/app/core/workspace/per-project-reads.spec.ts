import { firstValueFrom, of, throwError, timer, map } from 'rxjs';
import { describe, expect, it } from 'vitest';
import { readEachProject } from './per-project-reads';

describe('readEachProject (AGT-5116)', () => {
  it('answers in project order and turns a failed project into null', async () => {
    const reads = await firstValueFrom(readEachProject(['Slow', 'Broken', 'Fast'], project => {
      if (project === 'Broken') return throwError(() => new Error('down'));
      return timer(project === 'Slow' ? 20 : 0).pipe(map(() => project.length));
    }));
    expect(reads).toEqual([
      { project: 'Slow', value: 4 },
      { project: 'Broken', value: null },
      { project: 'Fast', value: 4 },
    ]);
  });

  it('answers an empty scope without a request', async () => {
    let calls = 0;
    expect(await firstValueFrom(readEachProject([], () => { calls++; return of(1); }))).toEqual([]);
    expect(calls).toBe(0);
  });
});
