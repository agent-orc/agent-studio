import { DestroyRef, Injectable, inject, signal } from '@angular/core';
import { replaceStudioRouteQuery } from '../../../studio-shell/services/studio-route';
import { overviewRouteQuery } from '../../state/document-overview-route';

export const DOCUMENT_FILTER_GROUPS = ['kind', 'area', 'facet', 'owner'] as const;
export type DocumentFilterGroup = typeof DOCUMENT_FILTER_GROUPS[number];
export type DocumentBoardRows = 'one' | 'kind';

const EMPTY_SELECTION: Readonly<Record<DocumentFilterGroup, readonly string[]>> = {
  kind: [], area: [], facet: [], owner: [],
};

@Injectable()
export class DocumentBoardViewStateService {
  readonly visible = signal(false);
  readonly query = signal('');
  readonly onlyCheck = signal(false);
  readonly rows = signal<DocumentBoardRows>('one');
  readonly selection = signal(EMPTY_SELECTION);

  constructor() {
    const hydrate = () => this.hydrate();
    globalThis.addEventListener('hashchange', hydrate);
    globalThis.addEventListener('popstate', hydrate);
    inject(DestroyRef).onDestroy(() => {
      globalThis.removeEventListener('hashchange', hydrate);
      globalThis.removeEventListener('popstate', hydrate);
    });
  }

  hydrate(): void {
    const route = overviewRouteQuery();
    const board = route?.get('board');
    const params = new URLSearchParams(board ?? '');
    this.visible.set(board != null);
    this.query.set(params.get('q') ?? '');
    this.onlyCheck.set(params.get('check') === '1');
    this.rows.set(params.get('rows') === 'kind' ? 'kind' : 'one');
    this.selection.set({
      kind: selected(params, 'kind'), area: selected(params, 'area'),
      facet: selected(params, 'facet'), owner: selected(params, 'owner'),
    });
  }

  setView(view: 'list' | 'board'): void {
    this.visible.set(view === 'board');
    this.commit();
  }

  setQuery(query: string): void {
    this.query.set(query);
    this.commit();
  }

  setOnlyCheck(active: boolean): void {
    this.onlyCheck.set(active);
    this.commit();
  }

  setRows(rows: DocumentBoardRows): void {
    this.rows.set(rows);
    this.commit();
  }

  toggle(group: DocumentFilterGroup, id: string): void {
    this.selection.update(selection => {
      const current = selection[group];
      const next = current.includes(id) ? current.filter(value => value !== id) : [...current, id];
      return { ...selection, [group]: next };
    });
    this.commit();
  }

  clearFilters(): void {
    this.query.set('');
    this.onlyCheck.set(false);
    this.selection.set(EMPTY_SELECTION);
    this.commit();
  }

  private commit(): void {
    if (!overviewRouteQuery()) return;
    const params = new URLSearchParams();
    if (this.query().trim()) params.set('q', this.query().trim());
    if (this.onlyCheck()) params.set('check', '1');
    if (this.rows() === 'kind') params.set('rows', 'kind');
    for (const group of DOCUMENT_FILTER_GROUPS) {
      for (const id of this.selection()[group]) params.append(group, id);
    }
    replaceStudioRouteQuery({ board: this.visible() ? params.toString() || '1' : null });
  }
}

function selected(params: URLSearchParams, group: DocumentFilterGroup): string[] {
  return [...new Set(params.getAll(group).filter(Boolean))];
}
