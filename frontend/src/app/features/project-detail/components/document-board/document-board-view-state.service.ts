import { DestroyRef, Injectable, inject, signal } from '@angular/core';
import { replaceStudioRouteQuery } from '../../../../core/navigation/studio-route';
import { overviewRouteQuery } from '../../state/document-overview-route';

export const DOCUMENT_FILTER_GROUPS = ['kind', 'area', 'facet', 'owner'] as const;
export type DocumentFilterGroup = typeof DOCUMENT_FILTER_GROUPS[number];
export type DocumentOverviewView = 'board' | 'list' | 'wiki';
export type DocumentBoardRows = 'one' | 'kind';

const EMPTY_SELECTION: Readonly<Record<DocumentFilterGroup, readonly string[]>> = {
  kind: [], area: [], facet: [], owner: [],
};

@Injectable()
export class DocumentBoardViewStateService {
  readonly activeView = signal<DocumentOverviewView>('board');
  readonly query = signal('');
  readonly onlyCheck = signal(false);
  readonly onlyDecisions = signal(false);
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
    const view = route?.get('view');
    this.activeView.set(view === 'wiki' || view === 'list' ? view
      : board == null && route?.has('dossier') ? 'list' : 'board');
    this.query.set(params.get('q') ?? '');
    this.onlyCheck.set(params.get('check') === '1');
    this.onlyDecisions.set(params.get('decisions') === '1');
    this.rows.set(params.get('rows') === 'kind' ? 'kind' : 'one');
    this.selection.set({
      kind: selected(params, 'kind'), area: selected(params, 'area'),
      facet: selected(params, 'facet'), owner: selected(params, 'owner'),
    });
  }

  setView(view: DocumentOverviewView): void {
    this.activeView.set(view);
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

  setOnlyDecisions(active: boolean): void {
    this.onlyDecisions.set(active);
    this.commit();
  }

  clearKind(): void {
    this.selection.update(selection => ({ ...selection, kind: [] }));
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
    this.onlyDecisions.set(false);
    this.selection.set(EMPTY_SELECTION);
    this.commit();
  }

  private commit(): void {
    const route = overviewRouteQuery();
    if (!route) return;
    const params = new URLSearchParams();
    if (this.query().trim()) params.set('q', this.query().trim());
    if (this.onlyCheck()) params.set('check', '1');
    if (this.onlyDecisions()) params.set('decisions', '1');
    if (this.rows() === 'kind') params.set('rows', 'kind');
    for (const group of DOCUMENT_FILTER_GROUPS) {
      for (const id of this.selection()[group]) params.append(group, id);
    }
    const view = this.activeView();
    replaceStudioRouteQuery({
      board: params.toString() || (view === 'board' && route.has('dossier') ? '1' : null),
      view: view === 'board' ? null : view,
    });
  }
}

function selected(params: URLSearchParams, group: DocumentFilterGroup): string[] {
  return [...new Set(params.getAll(group).filter(Boolean))];
}
