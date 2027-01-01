import { catchError, from, map, mergeMap, of, toArray, type Observable } from 'rxjs';

/** One project's answer to a workspace-wide read; `value` is null when that project's read failed. */
export interface ProjectRead<T> {
  readonly project: string;
  readonly value: T | null;
}

/**
 * Read one per-project endpoint for every project of a workspace-wide view
 * (AGT-5116), at most `concurrency` at a time, answering in the order given.
 * A failed project yields null instead of failing the view, so one broken
 * project does not hide the others.
 */
export function readEachProject<T>(
  projects: readonly string[],
  read: (project: string) => Observable<T>,
  concurrency = 4,
): Observable<ProjectRead<T>[]> {
  if (!projects.length) return of([]);
  return from(projects).pipe(
    mergeMap(project => read(project).pipe(
      map((value): ProjectRead<T> => ({ project, value })),
      catchError(() => of<ProjectRead<T>>({ project, value: null })),
    ), concurrency),
    toArray(),
    map(reads => projects.map(project => reads.find(entry => entry.project === project) ?? { project, value: null })),
  );
}

/** Signal equality for project name lists, so a refreshed registry with the same projects reads nothing again. */
export function sameProjects(a: readonly string[], b: readonly string[]): boolean {
  return a.length === b.length && a.every((name, index) => name === b[index]);
}
