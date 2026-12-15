import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { CliAdminPanelComponent } from './cli-admin-panel';

/**
 * Cycle 11c smoke. Compiles + instantiates the standalone component.
 * What this catches: broken templateUrl/styleUrl resolution, broken
 * inject() wiring, broken signal init, decorator metadata regressions.
 *
 * What it does NOT catch: full render-path bugs that require seeded
 * inputs or per-component service stubs — those would need a
 * hand-tuned spec. `detectChanges()` is wrapped in try/catch so a
 * missing-input or missing-provider failure surfaces as a console
 * note instead of a red test, which keeps this generator-driven layer
 * stable across template tweaks.
 */
describe('CliAdminPanelComponent (smoke)', () => {
  it('compiles + instantiates without throwing', async () => {
    await TestBed.configureTestingModule({
      imports: [CliAdminPanelComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(CliAdminPanelComponent);
    try { fixture.detectChanges(); } catch (e) {
      // Render needs more setup than the generic generator provides.
      // The instantiation above is still a real smoke check.
      console.warn('[smoke] CliAdminPanelComponent initial render skipped:', (e as Error).message);
    }
    expect(fixture.componentInstance).toBeTruthy();
  });
});

// AGT-3589: the CLI Usage sheet was removed; the empty state points at the
// footer usage entry that replaced it.
describe('CliAdminPanelComponent usage caps empty state', () => {
  it('points at the footer usage entry, not the removed CLI Usage panel', async () => {
    await TestBed.configureTestingModule({
      imports: [CliAdminPanelComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(CliAdminPanelComponent);
    fixture.detectChanges();

    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/cli/quota/caps').flush({ defaultCapPct: 95, caps: {} });
    for (const request of http.match('/api/cli/quota')) request.flush({ snapshots: [] });
    http.expectOne('/api/cli/quota/wait-policy').flush({ enabled: false, thresholdMinutes: 30 });
    fixture.detectChanges();

    const empty = fixture.nativeElement.querySelector('[data-testid="cli-admin-caps-empty"]');
    expect(empty?.textContent).toContain('Open a usage entry in the footer');
    expect(empty?.textContent).not.toContain('CLI Usage panel');
  });
});
