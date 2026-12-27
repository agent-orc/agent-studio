import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { IntegrationLaneComponent } from './integration-lane.component';
import { integrationLaneFixture } from './integration-lane-fixtures';
import type { IntegrationLaneSection } from '../../models/project-cycle-time.model';

async function render(lane: IntegrationLaneSection) {
  await TestBed.configureTestingModule({
    imports: [IntegrationLaneComponent],
    providers: [provideZonelessChangeDetection()],
  }).compileComponents();
  const fixture = TestBed.createComponent(IntegrationLaneComponent);
  fixture.componentRef.setInput('lane', lane);
  fixture.detectChanges();
  await fixture.whenStable();
  return fixture;
}

describe('IntegrationLaneComponent', () => {
  it('shows the five parts after coding, the lane wait and the reason shares', async () => {
    const root = (await render(integrationLaneFixture())).nativeElement as HTMLElement;

    expect(root.querySelector('[data-metric="lane-wait-median"] strong')?.textContent).toBe('1h');
    expect(root.querySelector('[data-metric="lane-wait-p90"] strong')?.textContent).toBe('2.5h');
    const parts = [...root.querySelectorAll('[data-testid="integration-lane-parts"] tbody tr')].map(r => r.getAttribute('data-part'));
    expect(parts).toEqual(['reviewSlotWait', 'reviewRuns', 'laneWait', 'ownCheck', 'mergePush']);
    expect(root.querySelector('tr[data-part="laneWait"]')?.textContent).toContain('Waiting for the integration lane');
    const other = root.querySelector('[data-testid="integration-lane-reasons"] tr[data-reason="otherDelivery"]')?.textContent ?? '';
    expect(other).toContain('Another delivery is checked');
    expect(other).toContain('60%');
  });

  it('names the blocking card and the quarantine repair card, and opens them', async () => {
    const fixture = await render(integrationLaneFixture());
    const opened: { jobId: string; watchPath: string }[] = [];
    fixture.componentInstance.openTask.subscribe(e => opened.push(e));
    const root = fixture.nativeElement as HTMLElement;

    const first = root.querySelector('[data-testid="integration-lane-longest"] tr[data-task="AGT-5301"]')!;
    expect(first.querySelector('[data-testid="integration-lane-holder"]')?.textContent).toContain('AGT-5299');
    (first.querySelector('[data-testid="integration-lane-holder"] button') as HTMLButtonElement).click();
    const held = root.querySelector('tr[data-task="AGT-5310"] [data-testid="integration-lane-holder"]')?.textContent ?? '';
    expect(held).toContain('Studio.Tests.BoardFilterTests.Persists');
    expect(held).toContain('AGT-5312');
    (root.querySelector('tr[data-task="AGT-5310"] th button') as HTMLButtonElement).click();

    expect(opened).toEqual([
      { jobId: 'task-agt-5299', watchPath: '/workspace/studio' },
      { jobId: 'task-agt-5310', watchPath: '/workspace/studio' },
    ]);
  });

  it('says so when no card waited for the lane', async () => {
    const lane = integrationLaneFixture();
    lane.wait = { ...lane.wait, count: 0, p50: null, p90: null, max: null, mean: null, total: 0 };
    lane.reasons = [];
    lane.longestWaits = [];
    const root = (await render(lane)).nativeElement as HTMLElement;

    expect(root.querySelector('[data-testid="integration-lane-empty"]')).not.toBeNull();
    expect(root.querySelector('[data-testid="integration-lane-longest"]')).toBeNull();
  });
});
