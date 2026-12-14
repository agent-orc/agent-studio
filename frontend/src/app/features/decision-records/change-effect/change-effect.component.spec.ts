import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { ChangeEffect } from '../decision-record';
import { ChangeEffectComponent } from './change-effect.component';

const effect: ChangeEffect = {
  decisionId: 'DEC-INST-12', changedAtUtc: '2026-12-01T10:00:00Z',
  area: { level: 'member', objectKind: 'team-member', objectId: 'prs_quality', teamIds: [], teamMemberIds: ['prs_quality'] },
  before: { startUtc: '2026-11-17T10:00:00Z', endUtc: '2026-12-01T10:00:00Z', runs: 22 },
  after: { startUtc: '2026-12-01T10:00:00Z', endUtc: '2026-12-15T10:00:00Z', runs: 24 },
  state: 'closed', outcome: 'better',
  reason: 'Better beyond its weekly variation: M4 Cost per run. No figure got worse by that much.',
  figures: [
    { figure: 'm1-acceptance', label: 'M1 Acceptance rate', unit: '% of resolved decisions', lowerIsBetter: false,
      before: 100, beforeBasis: 12, after: 100, afterBasis: 6, beforeWeeks: [100, 100], variation: 0, movement: 'within-variation' },
    { figure: 'm4-cost-per-run', label: 'M4 Cost per run', unit: 'USD', lowerIsBetter: true,
      before: 1.025, beforeBasis: 20, after: 0.6, afterBasis: 20, beforeWeeks: [1, 1.05], variation: 0.05, movement: 'better' },
    { figure: 'm2-rounds-per-card', label: 'M2 Rounds per card', unit: 'runs per card', lowerIsBetter: true,
      before: null, beforeBasis: 0, after: null, afterBasis: 0, beforeWeeks: [null, null], variation: null, movement: 'unknown' },
  ],
  overlaps: [{ kind: 'platform', atUtc: '2026-12-05T08:00:00Z', label: 'Platform deploy 9f9f to 8d8d', decisionId: null, sameArea: false }],
  computedAtUtc: '2026-12-15T11:00:00Z',
};

describe('ChangeEffectComponent', () => {
  function setup() {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(ChangeEffectComponent);
    fixture.componentRef.setInput('recordId', 'DEC-INST-12');
    fixture.detectChanges();
    return { fixture, http: TestBed.inject(HttpTestingController), host: fixture.nativeElement as HTMLElement };
  }

  it('shows the outcome, both windows and each figure before and after', async () => {
    const { fixture, http, host } = setup();
    http.expectOne({ method: 'POST', url: '/api/decision-records/DEC-INST-12/effect' }).flush(effect);
    await fixture.whenStable();

    expect(host.querySelector('[data-testid="change-effect-outcome"]')?.textContent).toContain('Better');
    expect(host.textContent).toContain('2026-11-17 to 2026-12-01');
    expect(host.textContent).toContain('2026-12-01 to 2026-12-15');
    const rows = [...host.querySelectorAll('[data-testid="change-effect-figure"]')];
    expect(rows).toHaveLength(3);
    expect(rows[1].textContent).toContain('1.025');
    expect(rows[1].textContent).toContain('0.6');
    expect(rows[1].textContent).toContain('Better');
    expect(rows[2].textContent).toContain('Not measurable');
    expect(host.querySelector('[data-testid="change-effect-overlap"]')?.textContent).toContain('Platform deploy');
    http.verify();
  });

  it('says so while the window is still measuring and when the change has no area', async () => {
    const { fixture, http, host } = setup();
    http.expectOne({ method: 'POST', url: '/api/decision-records/DEC-INST-12/effect' }).flush({
      ...effect, state: 'still-measuring', outcome: null, reason: 'Measuring until 20 affected runs (8 so far).', overlaps: [],
    });
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="change-effect-outcome"]')?.textContent).toContain('Still measuring');
    expect(host.textContent).toContain('to today');
    expect(host.textContent).toContain('No other change, deploy or new model inside the window.');

    fixture.componentRef.setInput('recordId', 'DEC-INST-13');
    fixture.detectChanges();
    http.expectOne({ method: 'POST', url: '/api/decision-records/DEC-INST-13/effect' }).flush({ error: 'change-effect-unavailable' }, { status: 404, statusText: 'Not Found' });
    await fixture.whenStable();
    expect(host.textContent).toContain('This change has no measurable area.');
  });
});
