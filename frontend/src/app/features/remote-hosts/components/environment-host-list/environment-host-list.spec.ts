import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import type { RemoteHost } from '../../models/remote-host.model';
import { groupPhysicalHosts } from '../../models/physical-host-group';
import { EnvironmentHostListComponent } from './environment-host-list';

const ROLE = {
  id: 'coding-1', name: 'agent-runner-01', capacityHostId: 'agent-runner-01',
  role: 'remote', serviceRole: 'coding', status: 'online', roleMaxParallelism: 8,
  activeTaskCount: 2,
} as RemoteHost;

function mount() {
  TestBed.configureTestingModule({
    imports: [EnvironmentHostListComponent],
    providers: [provideZonelessChangeDetection()],
  });
  const fixture = TestBed.createComponent(EnvironmentHostListComponent);
  fixture.componentRef.setInput('groups', groupPhysicalHosts([ROLE], false));
  fixture.componentRef.setInput('gates', [{
    id: 'gate-1', name: 'agent-runner-01', busy: 1, slots: 3, lastHeartbeat: '2026-11-01T22:03:00Z',
  }]);
  fixture.componentRef.setInput('slots', (host: RemoteHost) => host.activeTaskCount ?? 0);
  fixture.detectChanges();
  return fixture;
}

describe('EnvironmentHostListComponent', () => {
  it('includes a colocated gate worker in the machine slot total', () => {
    const fixture = mount();
    const machine = fixture.nativeElement.querySelector('[data-testid="remote-host-primary-row"]');
    expect(machine.textContent).toContain('3 / 11');
    expect(fixture.nativeElement.querySelectorAll('[data-host-row]').length).toBe(3);
  });

  it('gives machine, role and gate states an icon and accessible status text', () => {
    const fixture = mount();
    const rows = fixture.nativeElement.querySelectorAll('[data-host-row]') as NodeListOf<HTMLElement>;
    for (const row of rows) {
      const indicator = row.querySelector('app-status-indicator');
      expect(indicator?.textContent).toContain('Online');
      expect(indicator?.querySelector('[data-tone]')?.getAttribute('data-tone')).toBe('success');
      expect(indicator?.querySelector('[aria-hidden="true"]')).not.toBeNull();
    }
  });

  it('browses rows with the arrow keys and activates the chosen row on click', () => {
    const fixture = mount();
    const rows = fixture.nativeElement.querySelectorAll('[data-host-row]') as NodeListOf<HTMLButtonElement>;
    const selected: string[] = [];
    const activated: string[] = [];
    fixture.componentInstance.activated.subscribe(id => activated.push(id));
    fixture.componentInstance.browsed.subscribe(id => selected.push(id));
    rows[0].focus();
    rows[0].dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true }));
    expect(document.activeElement).toBe(rows[1]);
    expect(selected).toEqual(['coding-1']);
    expect(activated).toEqual([]);
    rows[1].click();
    expect(activated).toEqual(['coding-1']);
  });

  // AGT-3840: the review role read Online while provider-auth:codex was held.
  it('names a held capability on an Online role row', () => {
    TestBed.configureTestingModule({
      imports: [EnvironmentHostListComponent],
      providers: [provideZonelessChangeDetection()],
    });
    const fixture = TestBed.createComponent(EnvironmentHostListComponent);
    const review = {
      ...ROLE, id: 'review-1', serviceRole: 'review',
      heldCapabilities: [{ key: 'provider-auth:codex', state: 'indeterminate', cause: 'probe-indeterminate',
        detail: 'codex login status timed out after 30s' }],
    } as RemoteHost;
    fixture.componentRef.setInput('groups', groupPhysicalHosts([review], false));
    fixture.componentRef.setInput('slots', () => 0);
    fixture.detectChanges();

    const row = fixture.nativeElement.querySelector('[data-testid="remote-host-role-row"]') as HTMLElement;
    expect(row.dataset['status']).toBe('online');
    const held = row.querySelector('[data-testid="remote-host-role-held"]') as HTMLElement;
    expect(held.textContent?.trim()).toBe('Held: provider-auth:codex');
    expect(held.getAttribute('title'))
      .toBe('provider-auth:codex · probe indeterminate: codex login status timed out after 30s');
  });
});
