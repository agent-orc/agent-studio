import { READ_CODING_CAPACITY } from '../../../../models/coding-host-capacity';
import { of } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { CliAdminPanelComponent } from './cli-admin-panel';

/**
 * Generated start test: creates the component and renders it once. A failed
 * creation or a failed first render fails the test. Stub missing providers and
 * seed required inputs in this file.
 */
describe('CliAdminPanelComponent (smoke)', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('compiles + instantiates without throwing', async () => {
    // jsdom has no IntersectionObserver; the viewport-deferred blocks need one.
    vi.stubGlobal('IntersectionObserver', class { observe = vi.fn(); unobserve = vi.fn(); disconnect = vi.fn(); });
    await TestBed.configureTestingModule({
      imports: [CliAdminPanelComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        { provide: READ_CODING_CAPACITY, useValue: () => of(new Map()) },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(CliAdminPanelComponent);
    fixture.detectChanges();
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
        { provide: READ_CODING_CAPACITY, useValue: () => of(new Map()) },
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
