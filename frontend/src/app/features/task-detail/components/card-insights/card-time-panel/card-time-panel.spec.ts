import { type ComponentFixture, TestBed } from '@angular/core/testing';
import { CardTimePanelComponent } from './card-time-panel';

describe('CardTimePanelComponent', () => {
  let fixture: ComponentFixture<CardTimePanelComponent>;

  function render(inputs: Record<string, unknown>): HTMLElement {
    fixture = TestBed.createComponent(CardTimePanelComponent);
    for (const [name, value] of Object.entries(inputs)) fixture.componentRef.setInput(name, value);
    fixture.detectChanges();
    return fixture.nativeElement;
  }

  it.each([['idle', 'Loading'], ['error', 'could not be read'], ['ready', 'has not started']])('says why it is empty: %s', (state, text) => {
    expect(render({ loadState: state }).querySelector('[data-testid="card-time-empty"]')!.textContent).toContain(text);
  });

  it('shows four rows with their sums', () => {
    const element = render({ times: {
      from: '2026-12-25T08:00:00Z', to: '2026-12-25T10:00:00Z', open: false, seconds: 7200,
      spans: [{ phase: 'building', from: '2026-12-25T08:00:00Z', to: '2026-12-25T10:00:00Z' }], totals: [{ phase: 'building', seconds: 7200 }],
    } });

    expect([...element.querySelectorAll('[data-testid="card-time-row"]')].map(row => row.querySelector('[data-testid="card-time-total"]')!.textContent))
      .toEqual(['2h', '0s', '0s', '0s']);
    expect(element.querySelector('[data-testid="card-time-shortened"]')).toBeNull();
  });
});
