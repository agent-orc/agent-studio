import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import type { RemoteHost, RemoteHostCapabilityHealth } from '../../models/remote-host.model';
import { hostSandboxChecks, HostSandboxChecksComponent } from './host-sandbox-checks';

function role(id: string, key: string, overrides: Partial<RemoteHostCapabilityHealth> = {}): RemoteHost {
  return {
    id, name: id, role: 'remote', address: null, clientId: id, status: 'online', os: 'Linux',
    lastHeartbeatAt: null, uptimeLabel: null, capabilities: [key], cliQuotas: [], stats: null,
    capabilityHealth: [{
      key, category: id, advertisedStatus: 'ready', isFresh: true, healthState: 'healthy',
      advertisedAt: '2026-07-10T11:55:00Z', freshUntil: '2026-07-10T11:58:00Z',
      consecutiveFailures: 0, affectedClaims: [], recoveryHistory: [], ...overrides,
    }],
  };
}

function mount(roles: RemoteHost[], capabilities: string[]) {
  TestBed.configureTestingModule({ imports: [HostSandboxChecksComponent], providers: [provideZonelessChangeDetection()] });
  const fixture = TestBed.createComponent(HostSandboxChecksComponent);
  fixture.componentRef.setInput('checks', hostSandboxChecks(roles));
  fixture.componentRef.setInput('capabilities', capabilities);
  fixture.detectChanges();
  return fixture;
}

describe('HostSandboxChecksComponent', () => {
  it('keeps the role rows across reordered snapshots and clears a recovered write failure', () => {
    const write = 'coding:codex-results-write';
    const read = 'review:codex-checkout-read';
    const denied = role('coding', write, { advertisedStatus: 'unavailable', detail: 'bwrap failed' });
    const fixture = mount([denied, role('review', read)], [write, read, 'platform:linux']);
    const element: HTMLElement = fixture.nativeElement;
    const rows = element.querySelectorAll('app-status-indicator');
    expect(rows[0].textContent).toContain('Codex research: Cannot write results');
    expect(rows[1].textContent).toContain('Codex review: Can read checkout');
    expect(element.textContent).toContain('bwrap failed');
    expect(element.querySelector('ul')?.textContent).toBe('platform:linux');

    fixture.componentRef.setInput('checks', hostSandboxChecks([role('review', read), role('coding', write)]));
    fixture.detectChanges();
    const refreshed = element.querySelectorAll('app-status-indicator');
    expect(refreshed[0]).toBe(rows[1]);
    expect(refreshed[1]).toBe(rows[0]);
    expect(refreshed[1].textContent).toContain('Codex research: Can write results');
    expect(element.textContent).not.toContain('bwrap failed');
    expect(element.textContent).not.toContain('Allow the Codex sandbox');
  });

  it('keeps older host capabilities visible without inventing a verdict', () => {
    const fixture = mount([], ['executor:coding', 'platform:linux']);
    expect(fixture.nativeElement.querySelector('app-status-indicator')).toBeNull();
    expect(fixture.nativeElement.querySelectorAll('li')).toHaveLength(2);
  });
});
