import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { CollectorTelemetryComponent } from './collector-telemetry';

describe('CollectorTelemetryComponent', () => {
  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [CollectorTelemetryComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
  });

  it('renders the discarded count and prefills the mapping for that namespace', async () => {
    const http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(CollectorTelemetryComponent);
    http.expectOne('/api/telemetry/collectors').flush({
      activeClusters: ['hosting'],
      mappings: [],
      unmapped: [{ cluster: 'hosting', namespace: 'te-prod', count: 1 }],
    });
    await fixture.whenStable();
    const panel: HTMLElement = fixture.nativeElement;
    expect(panel.textContent).toContain('1 discarded');
    panel.querySelector<HTMLAnchorElement>('a')!.click();
    await fixture.whenStable();
    expect(panel.querySelector<HTMLInputElement>('#collector-namespace-mapping input')!.value).toBe('hosting');
    expect(panel.querySelectorAll<HTMLInputElement>('#collector-namespace-mapping input')[1].value).toBe('te-prod');
    http.verify();
  });

  it('keeps credential row identity on refresh and publishes a new credential when issuance succeeds', async () => {
    const http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(CollectorTelemetryComponent);
    const url = '/api/telemetry/collectors';
    const initial = { activeClusters: ['hosting'], mappings: [], unmapped: [] };
    http.expectOne(url).flush(initial);
    await fixture.whenStable();
    const panel: HTMLElement = fixture.nativeElement;
    const hosting = panel.querySelector<HTMLButtonElement>('[aria-label="Rotate credential for hosting"]')!;

    panel.querySelector<HTMLButtonElement>('[data-testid="collector-refresh"]')!.click();
    http.expectOne(url).flush({ ...initial, activeClusters: ['testing', 'hosting'] });
    await fixture.whenStable();
    expect(panel.querySelector('[aria-label="Rotate credential for hosting"]')).toBe(hosting);

    const clusterInput = panel.querySelector<HTMLInputElement>('[data-testid="collector-new-cluster"]')!;
    clusterInput.value = 'preview';
    clusterInput.dispatchEvent(new Event('input'));
    await fixture.whenStable();
    const issue = panel.querySelector<HTMLButtonElement>('[data-testid="collector-issue"]')!;
    issue.click();
    const request = http.expectOne(url + '/preview/credential');
    await fixture.whenStable();
    expect(issue.getAttribute('aria-busy')).toBe('true');
    expect(hosting.disabled).toBe(true);
    request.flush({ cluster: 'preview', metricsEndpoint: 'https://studio.example/metrics', secret: 'fixture-only' });
    await vi.waitFor(() => expect(issue.getAttribute('aria-busy')).toBeNull());
    expect(panel.querySelector<HTMLInputElement>('[data-testid="collector-issued-token"]')?.value).toBe('fixture-only');
    expect(panel.querySelector('[aria-label="Rotate credential for preview"]')).not.toBeNull();
    http.verify();
  });
});
