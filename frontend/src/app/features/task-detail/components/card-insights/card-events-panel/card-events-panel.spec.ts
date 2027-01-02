import { type ComponentFixture, TestBed } from '@angular/core/testing';
import { AuthService } from '../../../../../services/auth.service';
import { CardEventsPanelComponent } from './card-events-panel';

describe('CardEventsPanelComponent', () => {
  let fixture: ComponentFixture<CardEventsPanelComponent>;

  beforeEach(() => TestBed.configureTestingModule({ providers: [
    { provide: AuthService, useValue: { status: () => null } },
  ] }));

  function render(inputs: Record<string, unknown>): HTMLElement {
    fixture = TestBed.createComponent(CardEventsPanelComponent);
    for (const [name, value] of Object.entries(inputs)) fixture.componentRef.setInput(name, value);
    fixture.detectChanges();
    return fixture.nativeElement;
  }

  it('switches the level and opens a row', async () => {
    const element = render({ timeline: [
      { ts: '2026-12-25T08:00:00Z', kind: 'orchestrator_escalated', actor: 'orchestrator', summary: 'Escalated to human.', details: { reason: 'The host is gone.' } },
      { ts: '2026-12-25T07:00:00Z', kind: 'execution_context', actor: 'system', summary: 'Context captured' },
    ] });
    const rows = () => element.querySelectorAll('[data-testid="card-event"]').length;
    expect(rows()).toBe(1);

    element.querySelector<HTMLButtonElement>('[data-testid="card-event-toggle"]')!.click();
    fixture.detectChanges();
    expect(element.querySelector('[data-testid="card-event-more"]')!.textContent).toContain('The host is gone.');

    element.querySelector<HTMLButtonElement>('[data-testid="card-events-everything"]')!.click();
    fixture.detectChanges();
    expect(rows()).toBe(2);
  });

  it('draws a long history in parts', () => {
    const element = render({ timeline: Array.from({ length: 250 }, () => ({ ts: '2026-12-25T08:00:00Z', kind: 'agent_run_finished', actor: 'agent', summary: '' })) });

    expect(element.querySelectorAll('[data-testid="card-event"]').length).toBe(200);
    element.querySelector<HTMLButtonElement>('[data-testid="card-events-older"]')!.click();
    fixture.detectChanges();
    expect(element.querySelectorAll('[data-testid="card-event"]').length).toBe(250);
  });

  it.each([['idle', 'Loading'], ['error', 'could not be read'], ['ready', 'Nothing is recorded']])('says why it is empty: %s', (state, text) => {
    expect(render({ loadState: state }).querySelector('[data-testid="card-events-empty"]')!.textContent).toContain(text);
  });
});
