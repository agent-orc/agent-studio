import { type ComponentFixture, TestBed } from '@angular/core/testing';
import { CardCostRecordsComponent } from './card-cost-records';

describe('CardCostRecordsComponent', () => {
  let fixture: ComponentFixture<CardCostRecordsComponent>;

  function render(inputs: Record<string, unknown>): HTMLElement {
    fixture = TestBed.createComponent(CardCostRecordsComponent);
    for (const [name, value] of Object.entries(inputs)) fixture.componentRef.setInput(name, value);
    fixture.detectChanges();
    return fixture.nativeElement;
  }

  const cost = { jobId: 'a', started: true, costUsd: 10.8, costComplete: true, subscription: false, costPer100LinesUsd: 2.5, changedLines: 432,
    parts: [{ part: 'build', costUsd: 10 }, { part: 'repairs', costUsd: 0.8 }],
    records: [
      { at: '2026-12-25T11:10:00Z', part: 'build', run: 1, step: null, model: 'Opus 5', written: 1, newInput: 2, readAgain: 3, costUsd: 10, containedInLater: true, containsEarlier: false },
      { at: '2026-12-26T11:10:00Z', part: 'repairs', run: 2, step: null, model: 'Opus 5', written: 2, newInput: 3, readAgain: 4, costUsd: 10.8, containedInLater: false, containsEarlier: true },
    ], reviews: [], reviewsCostUsd: 0, comparedDays: 30,
    compared: [{ jobId: 'b', key: 'FIX-2', title: 'Other', costUsd: 21.6, costPer100LinesUsd: null, thisCard: false }, { jobId: 'a', key: 'FIX-1', title: 'This', costUsd: 10.8, costPer100LinesUsd: 2.5, thisCard: true }] };

  it('crosses out a contained record and says why', () => {
    const element = render({ cost });
    const rows = element.querySelectorAll('[data-testid="card-record"]');

    expect(rows[0].querySelectorAll('s').length).toBe(7);
    expect(rows[1].querySelector('s')).toBeNull();
    expect(element.querySelector('[data-testid="card-records-contained"]')).not.toBeNull();
    expect(element.querySelector('[data-testid="card-records-sum"]')!.textContent).toContain('$10.80');
  });

  it('has no sentence about crossed out records without one', () => {
    expect(render({ cost: { ...cost, records: [cost.records[1]] } }).querySelector('[data-testid="card-records-contained"]')).toBeNull();
  });
});
