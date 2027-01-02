import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { describe, expect, it } from 'vitest';
import { TaskDetailComponent } from '../../task-detail';

/** AGT-5867: what stops the card stands in the panel at the top, what informs stands below the tiles. */
describe('TaskOverviewTabComponent', () => {
  async function open(info: Record<string, unknown>) {
    await TestBed.configureTestingModule({
      imports: [TaskDetailComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(TaskDetailComponent);
    fixture.componentRef.setInput('detail', { info: { id: 'DEMO-7', key: 'DEMO-7', taskKey: 'demo::DEMO-7', projectName: 'demo', watchPath: '/demo', ...info } });
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    return { host, stops: host.querySelector('[data-testid="card-now-stops"]')! };
  }

  it('names the reason of the server and the cards that wait in the panel', async () => {
    const { stops } = await open({ state: '5e-escalated', waitingReason: 'waits for a free slot', transitiveWaiters: { count: 2, keys: ['AGT-1', 'AGT-2'] } });
    expect(stops.querySelector('[data-testid="card-waiting-reason"]')?.textContent).toContain('waits for a free slot');
    expect(stops.querySelector('[data-testid="detail-held-cards"]')?.textContent).toContain('holds 2 cards:');
    expect(stops.querySelector('[data-testid="escalation-summary"]')).not.toBeNull();
  });

  it('shows the same state in the head and in the panel, then the tiles, then the outcome', async () => {
    const { host } = await open({ state: '1-preparation', blockedBy: ['AGT-9'] });
    expect(host.querySelector('[data-testid="task-state"]')?.textContent).toContain('Blocked');
    expect(host.querySelector('[data-testid="card-now-headline"]')?.textContent).toContain('A decision is missing: AGT-9');
    const order = [...host.querySelectorAll('app-card-now, app-card-figures, app-archived-task-notice, app-task-prompt-section, app-task-protocol-section')].map(item => item.localName);
    expect(order).toEqual(['app-card-now', 'app-card-figures', 'app-archived-task-notice', 'app-task-prompt-section', 'app-task-protocol-section']);
  });

  it('leaves the live step out while a person has to act', async () => {
    const { stops } = await open({ state: '5-human-review' });
    expect(stops.querySelector('app-task-live-status')).toBeNull();
  });
});
