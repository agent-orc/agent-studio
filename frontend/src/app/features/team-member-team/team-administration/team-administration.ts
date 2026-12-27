import { DatePipe, NgTemplateOutlet } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, input, model, output, signal, type TemplateRef } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui';
import { firstValueFrom } from 'rxjs';
import { teamHref } from '../../../core/navigation/studio-route';

interface GrantRenewal {
  grants: { principalId: string; expiresAt: string }[];
  skipped: { instanceId: string; displayName: string; roleTitle: string; reason: string }[];
}

/** The team-wide Owner actions, and which members the last grant renewal reached (AGT-5457). */
@Component({
  selector: 'app-team-administration',
  imports: [DatePipe, NgTemplateOutlet, PendingButtonDirective],
  templateUrl: './team-administration.html',
  styleUrl: './team-administration.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamAdministrationComponent {
  readonly workspaceId = input.required<string>();
  readonly verification = input<TemplateRef<unknown> | null>(null);
  /** The action that is running on the Team page, or an empty string. */
  readonly busy = model('');
  readonly started = output<void>();
  readonly renewed = output<void>();
  readonly renewFailed = output<unknown>();
  readonly stopAll = output<void>();

  private readonly http = inject(HttpClient);
  private readonly result = signal<(GrantRenewal & { workspaceId: string }) | null>(null);
  readonly renewal = computed(() => {
    const result = this.result();
    if (result?.workspaceId !== this.workspaceId()) return null;
    return {
      members: new Set(result.grants.map(grant => grant.principalId)).size,
      until: result.grants.map(grant => grant.expiresAt).sort()[0] ?? null,
      skipped: result.skipped.map(member => ({
        ...member, href: teamHref({ kind: 'team', teamMemberId: member.instanceId, workspaceId: result.workspaceId }),
      })),
    };
  });

  async renew(): Promise<void> {
    const workspaceId = this.workspaceId();
    this.result.set(null);
    this.busy.set('Renew team grants');
    this.started.emit();
    try {
      const result = await firstValueFrom(this.http.post<GrantRenewal>(
        `/api/workspaces/${encodeURIComponent(workspaceId)}/team-members/renew-grants`, {}));
      if (workspaceId !== this.workspaceId()) return;
      this.result.set({ ...result, workspaceId });
      this.renewed.emit();
    } catch (failure) {
      if (workspaceId === this.workspaceId()) this.renewFailed.emit(failure);
    } finally { this.busy.set(''); }
  }

  requestStopAll(): void {
    this.result.set(null);
    this.stopAll.emit();
  }
}
