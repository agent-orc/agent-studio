import { type ComponentFixture, TestBed } from '@angular/core/testing';
import { CardCostPanelComponent } from './card-cost-panel';

describe('CardCostPanelComponent', () => {
  let fixture: ComponentFixture<CardCostPanelComponent>;

  function render(inputs: Record<string, unknown>): HTMLElement {
    fixture = TestBed.createComponent(CardCostPanelComponent);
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

  it('shows the sum and names the subscription only when there is one', () => {
    expect(render({ cost }).querySelector('[data-testid="card-cost-sum"]')!.textContent).toBe('$10.80');
    expect(render({ cost }).textContent).not.toContain('subscription');
    expect(render({ cost: { ...cost, subscription: true } }).textContent).toContain('What the tokens would cost at list prices. Your subscription does not charge it.');
  });

  it('says when a model has no price, and when the cost cannot be read', () => {
    expect(render({ cost: { ...cost, costComplete: false } }).textContent).toContain('has no list price');
    expect(render({ cost: null, loadState: 'error' }).textContent).toContain('could not be read');
  });
});
