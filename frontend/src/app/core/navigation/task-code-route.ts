import { decodeRoutePart, routeSegmentOf, withRouteSegment } from './url-hash.util';
import { taskPaneFromPath } from './task-detail-pane';

/** A line of a file. The old side holds the lines a change removed. */
export interface CodeLineRef {
  readonly side: 'new' | 'old';
  readonly number: number;
}

/** What the Code tab shows: `#/tasks/<key>/code/files/<path>?line=42`, `.../code/structure` or `.../code/commits`. */
export interface TaskCodeLocation {
  readonly view: 'files' | 'structure' | 'commits';
  readonly path: string | null;
  readonly line: CodeLineRef | null;
  readonly mode: 'changes' | 'whole' | 'preview';
  /** One commit of the card; without it the change of the whole card is shown. */
  readonly commit: string | null;
  /** One part of the product (AGT-5862); the list then holds only its files. */
  readonly part: string | null;
}

export const EMPTY_CODE_LOCATION: TaskCodeLocation = {
  view: 'files', path: null, line: null, mode: 'changes', commit: null, part: null,
};

/** The Code location the hash names; another address gives the empty one. */
export function readTaskCodeLocation(hash: string): TaskCodeLocation {
  const [path, query = ''] = (routeSegmentOf(hash) ?? '').split('?', 2);
  const [, tasks, , pane, view, ...file] = path.split('/');
  if (tasks !== 'tasks' || pane !== 'code' || (view !== 'files' && view !== 'structure' && view !== 'commits')) return EMPTY_CODE_LOCATION;
  if (view !== 'files') return { ...EMPTY_CODE_LOCATION, view };
  const values = new URLSearchParams(query);
  const line = /^(old-)?([1-9]\d{0,7})$/.exec(values.get('line') ?? '');
  const mode = values.get('show');
  const commit = values.get('commit') ?? '';
  return {
    view,
    path: file.map(decodeRoutePart).join('/') || null,
    line: line ? { side: line[1] ? 'old' : 'new', number: Number(line[2]) } : null,
    mode: mode === 'whole' || mode === 'preview' ? mode : 'changes',
    commit: /^[0-9a-f]{7,64}$/i.test(commit) ? commit : null,
    part: values.get('part') || null,
  };
}

/** The hash for a location of the task the address shows now, or null when it shows no task. */
export function withTaskCodeLocation(hash: string, location: TaskCodeLocation): string | null {
  const [, tasks, reference, pane] = (routeSegmentOf(hash) ?? '').split('?', 1)[0].split('/');
  if (tasks !== 'tasks' || !reference || (pane !== undefined && !taskPaneFromPath(pane))) return null;
  const base = `/tasks/${reference}/code/${location.view}`;
  if (location.view !== 'files') return withRouteSegment(hash, base);
  const query = new URLSearchParams();
  if (location.line) query.set('line', codeLineToken(location.line));
  if (location.mode !== 'changes') query.set('show', location.mode);
  if (location.commit) query.set('commit', location.commit);
  if (location.part) query.set('part', location.part);
  const file = location.path ? '/' + location.path.split('/').map(encodeURIComponent).join('/') : '';
  return withRouteSegment(hash, base + file + (query.size ? `?${query}` : ''));
}

/** `42` for a line of the file as it is now, `old-42` for a removed line. */
export function codeLineToken(line: CodeLineRef): string {
  return (line.side === 'old' ? 'old-' : '') + line.number;
}
