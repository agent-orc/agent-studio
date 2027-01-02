import { type ComponentFixture, TestBed } from '@angular/core/testing';
import { HostAliasService } from '../../../../../components/identity-chip/host-alias.service';
import { CardAttemptsPanelComponent } from './card-attempts-panel';

describe('CardAttemptsPanelComponent', () => {
  let fixture: ComponentFixture<CardAttemptsPanelComponent>;

  beforeEach(() => TestBed.configureTestingModule({ providers: [{ provide: HostAliasService, useValue: { display: (id: string) => ({ label: id }) } }] }));

  function render(inputs: Record<string, unknown>): HTMLElement {
    fixture = TestBed.createComponent(CardAttemptsPanelComponent);
    for (const [name, value] of Object.entries(inputs)) fixture.componentRef.setInput(name, value);
    fixture.detectChanges();
    return fixture.nativeElement;
  }

  const run = (index: number, change: object = {}) => ({ index, status: 'completed', startedAt: '2026-12-25T09:30:00Z', durationSeconds: 6000, ...change });

  it('lists the newest attempt first and opens its log', () => {
    const element = render({ runs: [run(1, { executionLocation: { state: 'finished', executionKind: 'remote', hostDisplayName: 'build-1' } }), run(2, { status: 'running', durationSeconds: null })] });
    const opened: number[] = [];
    fixture.componentInstance.openLog.subscribe(item => opened.push(item.index));
    const rows = [...element.querySelectorAll('[data-testid="card-attempt-row"]')];

    expect(rows[0].textContent).toContain('Running');
    expect(rows[0].textContent).toContain('–');
    expect(rows[1].textContent).toContain('build-1');
    element.querySelector<HTMLButtonElement>('[data-testid="card-attempt-1"]')!.click();
    expect(opened).toEqual([1]);
  });

  it('says that the agent has not started', () => {
    expect(render({ runs: [] }).textContent).toContain('The agent has not started on this card yet.');
  });
});
