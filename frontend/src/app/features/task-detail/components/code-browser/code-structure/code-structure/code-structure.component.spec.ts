import { signal, provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { CardStructureView } from '../../../../../../models/card-structure.model';
import { CodeBrowserState } from '../../code-browser.state';
import { CodeStructureService } from '../code-structure.service';
import { CodeStructureComponent } from './code-structure.component';

const measured = (olderThanChange: boolean, commit = 'a') => ({ commit: commit.repeat(40), at: '2026-12-28T04:33:00', olderThanChange });
const file = (path: string, covered: number | null, lines: number | null, change: object = {}) => ({
  path, part: 'server/backend/Git', deleted: false, isCode: true, coveredLines: covered, lines, branches: 4, changes: 2, usedBy: 3, ...change,
});
const VIEW: CardStructureView = {
  delivery: 'ready', headSha: 'c'.repeat(40), measurement: measured(false), coverage: measured(false),
  parts: [
    { id: 'server/backend/Git', name: 'Git', area: 'server', files: 2, added: 620, removed: 25, coveredLines: 84, lines: 100 },
    { id: 'server/backend/Runner', name: 'Runner', area: 'server', files: 1, added: 3, removed: 0, coveredLines: null, lines: null },
  ],
  links: [{ from: 'server/backend/Git', to: 'server/backend/Runner', uses: 27 }],
  files: [file('backend/Git/A.cs', 10, 50), file('backend/Git/Gone.cs', null, null, { deleted: true }),
    file('backend/Git/New.cs', null, null, { branches: null, changes: null, usedBy: null }), file('web/a.html', null, null, { isCode: false })],
  otherFiles: 1, created: [{ kind: 'setting', name: 'Git:Path', path: 'backend/Git/A.cs', line: 7 }], unreadFiles: 2,
};

describe('CodeStructureComponent', () => {
  let fixture: ComponentFixture<CodeStructureComponent>;
  let width = 1000;
  const view = signal<CardStructureView | null>(null);
  const failed = signal(false);
  const state = { openPart: vi.fn(), openAt: vi.fn() };
  const retry = vi.fn();

  const show = (change: Partial<CardStructureView> = {}): void => {
    view.set({ ...VIEW, ...change });
    fixture = TestBed.createComponent(CodeStructureComponent);
    fixture.detectChanges();
    TestBed.tick();
    fixture.detectChanges();
  };
  const all = (id: string): HTMLElement[] => [...fixture.nativeElement.querySelectorAll(`[data-testid="${id}"]`)];
  const text = (id: string): string | null => all(id)[0]?.textContent?.replace(/\s+/g, ' ').trim() ?? null;

  beforeEach(() => {
    width = 1000;
    failed.set(false);
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class {
      constructor(private readonly changed: () => void) {}
      observe(element: Element): void {
        Object.defineProperty(element, 'clientWidth', { configurable: true, value: width });
        this.changed();
      }
      disconnect(): void { /* nothing is held */ }
    });
    TestBed.configureTestingModule({ imports: [CodeStructureComponent], providers: [provideZonelessChangeDetection(),
      { provide: CodeBrowserState, useValue: state }, { provide: CodeStructureService, useValue: { view, failed, retry } }] });
  });
  afterEach(() => vi.unstubAllGlobals());

  it('draws the parts with their uses and opens the files of one', () => {
    show();
    expect(text('code-parts-note')).toBe('2 parts');
    expect(text('code-part-arrow')).toBe('27');
    expect(text('code-parts-links')).toBe('Git (Server) uses Runner (Server) 27 times');
    expect(all('code-part')[0].getAttribute('aria-label')).toBe('Git, Server, 2 files, +620 −25 lines, 84 % with a test. Show its files');
    expect(text('code-parts-hints')).toBe('An arrow means “uses”. The number says how often. A click on a part shows its files. '
      + '1 changed file is a test, a document or another file outside these parts.');
    all('code-part')[1].dispatchEvent(new MouseEvent('click', { bubbles: true }));
    expect(state.openPart).toHaveBeenCalledWith('server/backend/Runner');
  });

  it('lists the same facts in a narrow panel', () => {
    width = 358;
    show();
    expect(all('code-parts-map')).toHaveLength(0);
    expect(all('code-part').map(row => row.textContent?.replace(/\s+/g, ' ').trim())).toEqual([
      'GitServer2 files, +620 −2584 % with a testuses Runner 27 times', 'RunnerServer1 file, +3 −0– with a test',
    ]);
  });

  it('lists code files with what was measured, and opens one', () => {
    show();
    const rows = all('code-untested-file').map(row => [...row.querySelectorAll('td')].map(cell => cell.textContent?.replace(/\s+/g, ' ').trim()));
    expect(rows).toEqual([['A.csbackend/Git/', '40', '4', '2', '3'], ['New.csbackend/Git/', '–', '–', '–', '–']]);
    all('code-untested-file')[0].querySelector('button')!.click();
    expect(state.openAt).toHaveBeenCalledWith('backend/Git/A.cs');
  });

  it('groups what is new and leaves out empty groups', () => {
    show();
    expect(all('code-new-group').map(row => row.textContent?.trim())).toEqual(['Settings 1']);
    expect(text('code-new')).toContain('2 files are too large to look for new entries');
    all('code-new-entry')[0].querySelector('button')!.click();
    expect(state.openAt).toHaveBeenCalledWith('backend/Git/A.cs', 7);
    show({ created: [] });
    expect(text('code-new-empty')).toBe('This change adds no address, part of the interface, setting or public type.');
  });

  it('names the measured commit when it does not contain the change', () => {
    show({ measurement: measured(true), coverage: measured(true) });
    expect(text('code-parts-note')).toBe('2 parts · measured at aaaaaaaa on 28 Dec, 04:33, without this change');
    show({ measurement: measured(true), coverage: measured(true, 'b') });
    expect(text('code-parts-note')).toBe('2 parts · code measured at aaaaaaaa on 28 Dec, 04:33, tests measured at bbbbbbbb on 28 Dec, 04:33, without this change');
  });

  it('shows the parts without bars when nothing was measured', () => {
    show({ measurement: null, coverage: null, links: [] });
    expect(all('code-part')).toHaveLength(2);
    expect(fixture.nativeElement.querySelector('.part__bar')).toBeNull();
    expect(text('code-parts-hints')).toContain('The product has not been measured yet.');
    expect(text('code-untested-empty')).toBe('The product has not been measured yet.');
  });

  it.each([
    [{ delivery: 'none', parts: [] }, 'This card has no commit yet, so there is no structure to show.'],
    [{ delivery: 'unavailable', parts: [] }, 'The commits of this card are no longer in the repository.'],
    [{ parts: [] }, 'This change touches no part of the product code.'],
  ] as const)('says why there is nothing to show', (change, reason) => {
    show(change as unknown as Partial<CardStructureView>);
    expect(text('code-structure-empty')).toBe(reason);
  });

  it('offers another try when the read failed', () => {
    show();
    view.set(null);
    failed.set(true);
    fixture.detectChanges();
    all('code-structure-error')[0].querySelector('button')!.click();
    expect(retry).toHaveBeenCalled();
  });
});
