import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { DocumentColumn, DocumentStateOption, WorkbenchOverviewItem } from '../../../../models/project-docs.model';
import { NowTickService } from '../../../../services/now-tick.service';
import { TagRegistryStore } from '../../../../services/tag-registry.store';
import { DocumentBoardViewStateService } from './document-board-view-state.service';
import { DocumentBoardComponent } from './document-board.component';

const columns: { id: DocumentColumn; label: string }[] = [
  { id: 'draft', label: 'Draft' }, { id: 'proposed', label: 'Proposed' },
  { id: 'in-delivery', label: 'In delivery' }, { id: 'current', label: 'Current' },
  { id: 'archived', label: 'Archived' },
];

function option(state: string, label: string, column: DocumentColumn): DocumentStateOption {
  return { state, label, column, columnLabel: columns.find(group => group.id === column)!.label };
}

const draft = option('draft', 'Draft', 'draft');
const open = option('open', 'Open', 'proposed');
const published = option('published', 'Published', 'current');
const outdated = option('outdated', 'Outdated', 'archived');

function item(id: string, kind: string, state: DocumentStateOption, tags: string[], check: boolean): WorkbenchOverviewItem {
  return {
    projectName: 'Demo',
    workbench: {
      id, title: `Routing ${id}`, key: `AGT-W${id}`, kind, state: state.state, stateLabel: state.label,
      column: state.column, status: 'draft', summary: '', phase: null, updatedAtUtc: '2026-12-01T10:00:00Z',
      entryPath: 'index.html', valid: true, error: null, sourceTaskKeys: [], owner: 'operator',
      ownerTitle: 'Operator', tags, stateCheck: check, derivedStateLabel: 'Draft', openDecisionCount: 1,
      documentation: {
        eligible: false, totalCount: 4, missingCount: 1, terminalCount: 1, openCount: 2, references: [],
      },
    },
  };
}

function render() {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(), provideHttpClientTesting(), DocumentBoardViewStateService,
      { provide: NowTickService, useValue: { now: signal(Date.parse('2026-12-08T11:00:00Z')) } },
    ],
  });
  const registry = TestBed.inject(TagRegistryStore);
  registry.set([
    { id: 'runner', kind: 'area', label: 'Runner', color: '', description: '' },
    { id: 'studio', kind: 'area', label: 'Studio', color: '', description: '' },
    { id: 'routing', kind: 'facet', label: 'Routing', color: '', description: '' },
  ]);
  const view = TestBed.inject(DocumentBoardViewStateService);
  view.hydrate();
  const fixture = TestBed.createComponent(DocumentBoardComponent);
  fixture.componentRef.setInput('overview', {
    count: 4, items: [
      item('1', 'decision', open, ['runner', 'routing'], true),
      item('2', 'research', published, ['runner', 'routing'], false),
      item('3', 'guide', draft, ['studio', 'routing'], true),
      item('4', 'research', outdated, ['runner'], true),
    ],
    columns,
    kinds: [
      { id: 'decision', label: 'Decision', states: [draft, open, option('decided', 'Decided', 'current'), option('assumed', 'Assumed', 'current')] },
      { id: 'research', label: 'Research', states: [draft, published, outdated] },
      { id: 'guide', label: 'Guide', states: [draft, option('current', 'Current', 'current')] },
    ],
  });
  fixture.detectChanges();
  const http = TestBed.inject(HttpTestingController);
  http.expectOne('/api/projects/Demo/tags').flush({ items: [] });
  fixture.detectChanges();
  const root = fixture.nativeElement as HTMLElement;
  return { fixture, view, root, http };
}

function byTestId<T extends HTMLElement>(id: string): T {
  return document.querySelector<T>(`[data-testid="${id}"]`)!;
}

function clickChip(root: HTMLElement, label: string): void {
  const name = new RegExp(`^\\s*${label}\\b`);
  [...root.querySelectorAll<HTMLButtonElement>('button[aria-pressed]')]
    .find(button => name.test(button.textContent ?? ''))!.click();
}

function drag(root: HTMLElement, id: string, target: DocumentColumn): void {
  const dataTransfer = { setData: vi.fn(), effectAllowed: '', dropEffect: '' };
  const event = (type: string) => Object.assign(new Event(type, { bubbles: true, cancelable: true }), { dataTransfer });
  root.querySelector(`[data-document-id="${id}"]`)!.dispatchEvent(event('dragstart'));
  const column = root.querySelector(`[data-document-column="${target}"]`)!;
  column.dispatchEvent(event('dragover'));
  column.dispatchEvent(event('drop'));
}

function setReason(value: string): void {
  const reason = byTestId<HTMLInputElement>('workbench-state-reason');
  reason.value = value;
  reason.dispatchEvent(new Event('input'));
}

describe('DocumentBoardComponent', () => {
  beforeEach(() => history.replaceState(null, '', '/#/workbenches?board=1&filters=existing'));
  afterEach(() => history.replaceState(null, '', '/'));

  it('combines chip groups and search, updates counts, and restores a shared URL', () => {
    const { fixture, view, root } = render();
    const cardIds = () => [...root.querySelectorAll('[data-document-id]')].map(card => card.getAttribute('data-document-id'));
    expect(cardIds()).toEqual(['3', '1', '2', '4']);
    const archived = root.querySelector('[data-document-column="archived"] button')!;
    expect(archived.getAttribute('aria-expanded')).toBe('true');
    expect(archived.textContent).toContain('1');
    (archived as HTMLButtonElement).click();
    fixture.detectChanges();

    clickChip(root, 'Decision');
    clickChip(root, 'Research');
    [...root.querySelectorAll('button')].find(button => button.textContent?.includes('More filters'))!.click();
    fixture.detectChanges();
    for (const [group, chip] of [['Area', 'Runner'], ['Facet', 'Routing'], ['Owner', 'Operator']]) {
      [...root.querySelectorAll<HTMLButtonElement>('button[aria-expanded]')]
        .find(button => button.textContent?.trim() === group)!.click();
      fixture.detectChanges();
      clickChip(root, chip);
      fixture.detectChanges();
    }
    fixture.detectChanges();
    expect(cardIds()).toEqual(['1', '2']);

    const search = root.querySelector<HTMLInputElement>('input[type=search]')!;
    search.value = 'agt-w1';
    search.dispatchEvent(new Event('input'));
    clickChip(root, 'Only check');
    fixture.detectChanges();
    expect(cardIds()).toEqual(['1']);
    expect(root.querySelector('progress')?.getAttribute('aria-label')).toBe('1 of 3 cards done');
    const shared = location.hash;
    expect(shared).toContain('&filters=existing');
    view.clearFilters();
    history.replaceState(null, '', shared);
    window.dispatchEvent(new PopStateEvent('popstate'));
    fixture.detectChanges();
    expect(cardIds()).toEqual(['1']);
    expect(view.onlyCheck()).toBe(true);
    expect(view.selection().kind).toEqual(['decision', 'research']);
    expect(view.selection().area).toEqual(['runner']);
  });

  it('uses the single kind vocabulary, hatches unused groups, and lets operators collapse and reopen archived cards', () => {
    const { fixture, root } = render();
    clickChip(root, 'Research');
    clickChip(root, 'By kind');
    fixture.detectChanges();
    expect(root.querySelector('[data-kind-row="research"]')).toBeTruthy();
    expect(root.querySelector('[data-kind-row="decision"]')).toBeNull();
    expect(root.querySelector('[data-document-column="current"]')?.getAttribute('aria-label')).toBe('Published');
    expect(root.querySelector('[data-document-column="proposed"]')?.textContent).toContain('No state for this kind');
    const archive = root.querySelector<HTMLButtonElement>('[data-document-column="archived"] button')!;
    expect(root.querySelector('[data-document-id="4"]')).toBeTruthy();
    archive.click();
    fixture.detectChanges();
    expect(root.querySelector('[data-document-id="4"]')).toBeNull();
    archive.click();
    fixture.detectChanges();
    expect(root.querySelector('[data-document-id="4"]')).toBeTruthy();
  });

  it('collapses an empty Draft lane to a rail and expands it again when a draft shows (AGT-5022)', () => {
    const { fixture, root } = render();
    const rail = () => root.querySelector('[data-testid="document-board-draft-rail"]');
    const tracks = () => root.querySelector<HTMLElement>('.board-columns')!.style.getPropertyValue('--document-board-tracks');
    expect(rail()).toBeNull();
    expect(root.querySelector('[data-document-column="draft"] [data-document-id="3"]')).toBeTruthy();
    expect(tracks()).toBe('minmax(0, 1fr) minmax(0, 1fr) minmax(0, 1fr) minmax(0, 1fr) minmax(0, 1fr)');

    clickChip(root, 'Research');
    fixture.detectChanges();
    expect(rail()?.getAttribute('aria-label')).toBe('Draft, no documents');
    expect(tracks()).toBe('var(--studio-rail-width) minmax(0, 1fr) minmax(0, 1fr) minmax(0, 1fr) minmax(0, 1fr)');

    clickChip(root, 'Research');
    fixture.detectChanges();
    expect(rail()).toBeNull();
  });

  it('refuses an unavailable drop, then requires a state and reason before moving a Decision', () => {
    const { fixture, root, http } = render();
    const moved = vi.fn();
    fixture.componentInstance.documentMoved.subscribe(moved);
    drag(root, '1', 'in-delivery');
    fixture.detectChanges();
    expect(root.querySelector('[role="status"]')?.textContent).toContain('has no state in In delivery');
    http.expectNone(request => request.method === 'POST');

    drag(root, '1', 'current');
    fixture.detectChanges();
    const save = byTestId<HTMLButtonElement>('workbench-state-save');
    expect(save.disabled).toBe(true);
    byTestId<HTMLInputElement>('workbench-state-option-assumed').click();
    setReason('  Working assumption  ');
    fixture.detectChanges();
    save.click();
    const url = '/api/projects/Demo/workbenches/1/state';
    const request = http.expectOne(url);
    expect(request.request.body).toEqual({ state: 'assumed', reason: 'Working assumption', actor: 'Operator' });
    expect(moved).not.toHaveBeenCalled();
    request.flush({ error: 'The descriptor changed.' }, { status: 409, statusText: 'Conflict' });
    fixture.detectChanges();
    expect(byTestId('workbench-state-form').querySelector('[role="alert"]')?.textContent).toContain('The descriptor changed.');
    expect(root.querySelector('[data-document-column="proposed"] [data-document-id="1"]')).toBeTruthy();

    save.click();
    http.expectOne(url).flush({ success: true, state: 'assumed' });
    fixture.detectChanges();
    expect(moved).toHaveBeenCalledOnce();
    expect(byTestId('workbench-state-form')).toBeNull();
    http.verify();
  });

  it('opens the same reason form from the keyboard-accessible state button', () => {
    const { fixture, root, http } = render();
    root.querySelector<HTMLButtonElement>('[data-document-id="3"] button[aria-haspopup="dialog"]')!.click();
    fixture.detectChanges();
    byTestId<HTMLInputElement>('workbench-state-option-current').click();
    setReason('Ready to use.');
    fixture.detectChanges();
    byTestId<HTMLButtonElement>('workbench-state-save').click();
    http.expectOne('/api/projects/Demo/workbenches/3/state').flush({ success: true, state: 'current' });
    http.verify();
  });
});
