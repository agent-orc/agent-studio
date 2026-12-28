import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { beforeEach, describe, expect, it } from 'vitest';
import type { StudioHistoryRow } from '../../models/studio-version-text';
import { RunStudioHistoryComponent } from './run-studio-history';

const LIVE: StudioHistoryRow = { id: 'run-2', when: 'Mon 28 Dec, 08:00', version: '0.9.61', commit: '4c1e07ab2'.padEnd(40, '0'),
  tone: 'success', result: 'Live', text: 'The server runs this version.', cards: 3, outage: '51 s', duration: '2 h 26 min' };
const UNKNOWN: StudioHistoryRow = { id: 'run-1', when: 'Sun 27 Dec, 17:40', version: null, commit: 'b7720e9ac'.padEnd(40, '0'),
  tone: 'neutral', result: 'Not started', text: 'The live version stayed.', cards: null, outage: null, duration: null };

describe('RunStudioHistoryComponent (AGT-5538)', () => {
  let fixture: ComponentFixture<RunStudioHistoryComponent>;
  const rows = () => [...(fixture.nativeElement as HTMLElement).querySelectorAll<HTMLElement>('[data-testid="studio-version-history-row"]')];
  /** What a reader hears: the phone labels are hidden from assistive technology, the column headers name the cells. */
  const cells = (row: HTMLElement) => [...row.querySelectorAll('td')].map(cell => {
    const copy = cell.cloneNode(true) as HTMLElement;
    copy.querySelectorAll('[aria-hidden="true"]').forEach(node => node.remove());
    return copy.textContent!.trim();
  });
  const show = (...values: StudioHistoryRow[]) => { fixture.componentRef.setInput('rows', values); fixture.detectChanges(); };

  beforeEach(async () => {
    await TestBed.configureTestingModule({ imports: [RunStudioHistoryComponent], providers: [provideZonelessChangeDetection()] }).compileComponents();
    fixture = TestBed.createComponent(RunStudioHistoryComponent);
  });

  it('shows the result and the duration of each version', () => {
    show(LIVE);
    expect(cells(rows()[0])).toEqual(['Mon 28 Dec, 08:00', '0.9.61 · 4c1e07ab2', 'Live', 'The server runs this version.', '3', '51 s', '2 h 26 min']);
  });

  it('shows a dash for each value the record does not have', () => {
    show(UNKNOWN);
    expect(cells(rows()[0])).toEqual(['Sun 27 Dec, 17:40', 'b7720e9ac', 'Not started', 'The live version stayed.', '—', '—', '—']);
  });

  it('keeps the row of a version when a newer one comes first', () => {
    show(UNKNOWN);
    const before = rows()[0];
    show(LIVE, UNKNOWN);
    expect(rows()).toHaveLength(2);
    expect(rows()[1]).toBe(before);
  });
});
