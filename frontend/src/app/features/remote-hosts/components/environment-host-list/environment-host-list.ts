import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { ChangeDetectionStrategy, Component, ElementRef, input, output, viewChild } from '@angular/core';
import type { PhysicalHostGroup } from '../../models/physical-host-group';
import type { RemoteHost } from '../../models/remote-host.model';
import { roleSlotTotal } from '../../models/role-slots';
import { groupNotEnrolled } from '../../models/host-summary';
import { hostStatusIndicatorTone, hostStatusLabel } from '../../models/remote-host.model';
import { heldCauseLabel } from '../../../../models/held-capability-cause';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { differsFromStableLabel, type StableReleaseIdentity } from '../../models/host-release-drift';

@Component({
  selector: 'app-environment-host-list', standalone: true,
  imports: [AppTooltipDirective, StatusIndicatorComponent],
  templateUrl: './environment-host-list.html', styleUrl: './environment-host-list.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class EnvironmentHostListComponent {
  readonly statusTone = hostStatusIndicatorTone;
  readonly statusLabel = hostStatusLabel;
  readonly groups = input.required<readonly PhysicalHostGroup[]>();
  readonly gates = input<readonly { id: string; name: string; busy: number; slots: number; lastHeartbeat: string }[]>([]);
  readonly selected = input<string | null>(null);
  readonly slots = input.required<(host: RemoteHost) => number>();
  readonly now = input<number>(Date.now());
  readonly stableRelease = input<StableReleaseIdentity | null>(null);
  readonly browsed = output<string>();
  readonly activated = output<string>();
  private opener?: HTMLButtonElement;
  readonly enrollmentReason = 'No Task Server host identity and daemon instance reported';
  readonly claimReason = 'Claim gate closed: host load per core is above the claim threshold';

  machineHint(group: PhysicalHostGroup): string {
    const differs = this.differsLabel(group);
    return [
      group.machine.releaseDrift?.state === 'behind' && 'Behind Stable',
      differs && differs + '. ' + group.machine.releaseDrift?.reason,
      this.notEnrolled(group) && this.enrollmentReason,
      this.notClaiming(group) && this.claimReason,
    ].filter(Boolean).join('\n');
  }

  private readonly list = viewChild<ElementRef<HTMLElement>>('list');
  /** "differs from Stable 3d61e8b" for a machine whose worst role is another build (AGT-3689). */
  differsLabel(group: PhysicalHostGroup): string | null {
    return group.machine.releaseDrift?.state === 'differs' ? differsFromStableLabel(this.stableRelease()) : null;
  }
  /**
   * AGT-3840: an Online role can still hold a key that waiting work needs;
   * the row names it so the list is no longer a dead end.
   */
  heldLabel(role: RemoteHost): string | null {
    const held = role.status === 'retired' ? [] : role.heldCapabilities ?? [];
    if (!held.length) return null;
    return held.length === 1 ? `Held: ${held[0].key}` : `Held: ${held[0].key} +${held.length - 1}`;
  }
  heldTitle(role: RemoteHost): string {
    return (role.heldCapabilities ?? [])
      .map(hold => `${hold.key} · ${heldCauseLabel(hold.cause)}${hold.detail ? ': ' + hold.detail : ''}`)
      .join('\n');
  }
  roleLabel(role: RemoteHost): string {
    switch (role.serviceRole) {
      case 'coding': return 'Coding';
      case 'review': return 'Review';
      case 'deploy': return 'Run host';
      default: return 'Runner';
    }
  }
  hasGroup(name: string): boolean { return this.groups().some(group => group.name === name); }
  notEnrolled(group: PhysicalHostGroup): boolean { return groupNotEnrolled(group, this.now()); }
  notClaiming(group: PhysicalHostGroup): boolean {
    return group.roles.some(role => role.status !== 'retired' && role.claimLoadGate?.state === 'closed');
  }
  capacity(host: RemoteHost): number | null {
    return roleSlotTotal(host);
  }
  groupCapacity(group: PhysicalHostGroup): number | null {
    const values = group.roles.map(role => this.capacity(role));
    return values.every((value): value is number => value !== null)
      ? (values as number[]).reduce((sum, value) => sum + value, 0)
        + this.gates().filter(gate => gate.name === group.name).reduce((sum, gate) => sum + gate.slots, 0)
      : null;
  }
  groupSlots(group: PhysicalHostGroup): number {
    return group.roles.reduce((sum, role) => sum + this.slots()(role), 0)
      + this.gates().filter(gate => gate.name === group.name).reduce((sum, gate) => sum + gate.busy, 0);
  }
  private rows(): HTMLButtonElement[] {
    return Array.from(this.list()?.nativeElement.querySelectorAll<HTMLButtonElement>('[data-host-row]') ?? []);
  }

  activate(row: HTMLButtonElement): void {
    // A machine and its coding role can share a host id.
    this.opener = row;
    this.activated.emit(row.dataset['hostRow']!);
  }

  focusRow(id: string | null): void {
    const row = this.opener?.isConnected && this.opener.dataset['hostRow'] === id
      ? this.opener
      : this.rows().find(button => button.dataset['hostRow'] === id);
    this.opener = undefined;
    (row ?? this.list()?.nativeElement)?.focus();
  }

  onKeydown(event: KeyboardEvent): void {
    if ((event.target as HTMLElement).closest('input, textarea, select, [contenteditable="true"]')) return;
    const rows = this.rows();
    const index = rows.findIndex(row => row === document.activeElement);
    let next: number;
    switch (event.key) {
      case 'ArrowDown': next = Math.min(rows.length - 1, index + 1); break;
      case 'ArrowUp': next = Math.max(0, index - 1); break;
      case 'Home': next = 0; break;
      case 'End': next = rows.length - 1; break;
      case 'PageDown': next = Math.min(rows.length - 1, index + 8); break;
      case 'PageUp': next = Math.max(0, index - 8); break;
      default: return;
    }
    event.preventDefault(); event.stopPropagation();
    if (rows[next]) { rows[next].focus(); this.browsed.emit(rows[next].dataset['hostRow']!); }
  }
}
