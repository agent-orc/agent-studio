import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { HostRecoveryPanelComponent } from './host-recovery-panel.component';
import { formatDuration, symptomLabel, type HostRecoveryView } from '../../models/host-recovery.model';

const view = (patch: Partial<HostRecoveryView>): HostRecoveryView => ({
  outages: [{
    outage: {
      id: 'a1', watcherHost: 'kori', healthUrl: 'https://studio.example/healthz',
      startedAt: '2026-12-22T11:44:00Z', detectedAt: '2026-12-22T11:49:00Z', endedAt: '2026-12-22T12:15:00Z',
      failedChecks: 31, symptoms: ['no-connection', 'http-502'], lastDetail: 'HTTP 502 Bad Gateway',
    },
    durationSeconds: 31 * 60,
  }],
  previousRun: { verdict: 'GracefulShutdown', previousStartedAt: null, unclean: false },
  hosts: [],
  ...patch,
});

describe('HostRecoveryPanelComponent', () => {
  async function render(value: HostRecoveryView) {
    await TestBed.configureTestingModule({
      imports: [HostRecoveryPanelComponent],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
    const fixture = TestBed.createComponent(HostRecoveryPanelComponent);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/system/host-recovery').flush(value);
    http.verify();
    fixture.detectChanges();
    return fixture.nativeElement as HTMLElement;
  }

  it('lists each handed-over outage with start, end, duration and symptoms', async () => {
    const element = await render(view({}));
    const row = element.querySelector('[data-testid="host-recovery-outage"]')!;
    expect(row.textContent).toContain('2026-12-22 11:44 UTC');
    expect(row.textContent).toContain('2026-12-22 12:15 UTC');
    expect(row.textContent).toContain('31 min');
    expect(row.textContent).toContain('No connection, HTTP 502');
    expect(element.querySelector('[data-testid="host-recovery-unclean"]')).toBeNull();
  });

  it('names the services and containers that did not come back after an unclean stop', async () => {
    const element = await render(view({
      outages: [],
      previousRun: { verdict: 'SilentKill', previousStartedAt: '2026-12-20T08:00:00Z', unclean: true },
      hosts: [{
        host: 'runner-01', reportedAt: '2026-12-22T12:18:00Z', bootedAt: '2026-12-22T12:15:00Z', checkedCount: 5,
        notRunning: [
          { kind: 'unit', name: 'agent-studio-website.service', state: 'failed', running: false, detail: 'result exit-code' },
          { kind: 'unit', name: 'agent-runner.service', state: 'inactive (dead)', running: false, detail: 'exit code 4' },
        ],
      }],
    }));
    const stopped = Array.from(element.querySelectorAll('[data-testid="host-recovery-stopped"]')).map(item => item.textContent ?? '');
    expect(stopped).toHaveLength(2);
    expect(stopped[0]).toContain('agent-studio-website.service');
    expect(stopped[1]).toContain('exit code 4');
    expect(element.querySelector('[data-testid="host-recovery-no-outages"]')).not.toBeNull();
  });

  it('turns the unclean-stop note quiet once every reported service runs again', async () => {
    const element = await render(view({
      previousRun: { verdict: 'SilentKill', previousStartedAt: null, unclean: true },
      hosts: [{ host: 'runner-01', reportedAt: '2026-12-22T12:33:00Z', bootedAt: null, checkedCount: 5, notRunning: [] }],
    }));
    const note = element.querySelector('[data-testid="host-recovery-unclean"]')!;
    expect(note.getAttribute('data-down')).toBe('false');
    expect(note.querySelector('[data-testid="host-recovery-all-running"]')?.textContent).toContain('All 5 services and containers run.');
  });

  it('names the next step when no host has reported yet', async () => {
    const element = await render(view({ previousRun: { verdict: 'SilentKill', previousStartedAt: null, unclean: true } }));
    expect(element.querySelector('[data-testid="host-recovery-no-report"]')?.textContent).toContain('agent-host-services-report.timer');
  });

  it('formats symptoms and durations', () => {
    expect(symptomLabel('http-503')).toBe('HTTP 503');
    expect(symptomLabel('timeout')).toBe('Timeout');
    expect(formatDuration(31 * 60)).toBe('31 min');
    expect(formatDuration(95 * 60)).toBe('1 h 35 min');
    expect(formatDuration(null)).toBe('Open');
  });
});
