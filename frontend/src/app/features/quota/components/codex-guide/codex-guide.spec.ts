import { READ_CODING_CAPACITY } from '../../../../models/coding-host-capacity';
import { of } from 'rxjs';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { CodexGuideComponent } from './codex-guide';

describe('CodexGuideComponent', () => {
  async function render(inUse: number | null, used: number | null, rate: number | null, empty = false) {
    TestBed.configureTestingModule({
      imports: [CodexGuideComponent], providers: [provideHttpClient(), provideHttpClientTesting(),
        { provide: READ_CODING_CAPACITY, useValue: () => of(new Map()) }],
    });
    const fixture = TestBed.createComponent(CodexGuideComponent);
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/cli/quota/codex-runs-per-sign-in').flush({
      recommended: 3, minLimit: 1, maxLimit: 6,
      hosts: empty ? [] : [{ displayName: 'Maple', hostname: 'maple', validSignIns: 2, placesInUse: inUse, hostSlotsInForce: 5 }],
    });
    http.expectOne(req => req.url === '/api/cli/quota/history' && req.params.get('cli') === 'codex').flush({
      windows: [{ kind: 'session' }, { kind: 'weekly', forecast: { ratePctPerHour: rate, currentPct: used } }],
    });
    await fixture.whenStable();
    http.verify();
    return fixture;
  }

  it('scales weekly readings by occupied places, including reviews', async () => {
    const fixture = await render(2, 60, 4);
    expect(fixture.componentInstance.estimate()).toEqual({ perHour: 10, hours: 4 });
    expect(fixture.nativeElement.textContent).toContain('10%');
    expect(fixture.nativeElement.textContent).toContain('4 h');
  });

  it('shows zero hours when the week is spent', async () => {
    const fixture = await render(2, 100, 4);
    expect(fixture.componentInstance.estimate()?.hours).toBe(0);
  });

  it.each([[0, 60, 4], [null, 60, 4], [2, null, 4], [2, 60, null]])(
    'withholds both estimates for occupancy %s, usage %s and rate %s', async (busy, used, rate) => {
      const fixture = await render(busy, used, rate);
      expect(fixture.componentInstance.estimate()).toBeNull();
      expect(fixture.nativeElement.textContent.match(/Not enough readings yet/g)).toHaveLength(2);
    });

  it('uses a five-slot example when the installation is empty', async () => {
    const fixture = await render(null, null, null, true);
    expect(fixture.nativeElement.textContent).toContain('example host');
    expect(fixture.componentInstance.rows()[0]).toMatchObject({ slots: 5, places: 3, runs: 3 });
  });
});
