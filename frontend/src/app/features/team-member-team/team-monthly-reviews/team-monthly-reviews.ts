import { DatePipe, NgTemplateOutlet } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, TemplateRef, computed, effect, inject, input, output, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { ChangePreviewComponent, changePreviewHeaders, type ChangePreviewRequest } from '../../change-impact';
import { FirstLoadComponent } from '../../../components/first-load/first-load';
import { ReadStatus } from '../../../utils/first-load';
import { stepUpMessage } from '../../../services/step-up-error';
import { TeamMemberHandoverComponent, type Handover } from '../team-member-handover/team-member-handover';

/** A People partner proposal on the team page, with the state of its decision record (AGT-4984). */
export interface ReviewProposal {
  decisionId: string; kind: 'trim-sources' | 'model' | 'cadence' | 'retire' | string; question: string; summary: string;
  status: string; choice: string | null; addressedTo: string;
  modelCategory?: string | null; sessionsPerWeek?: number | null; excludedSources?: string[] | null;
}

/** One member's last monthly review and its proposals. */
export interface ReviewLine {
  memberId: string; projectId: string | null; month: string; atUtc: string; summary: string; proposals: ReviewProposal[];
}

/** A team member as the reviews name it; serving members can hold a handed-over relation. */
export interface ReviewMember { id: string; label: string; serving: boolean }

/**
 * AGT-4984 (owner decisions X8 and E59): one line per member with People partner's last
 * monthly review and its open proposals. Nothing changes until a proposal is accepted; the
 * acceptance shows the consequences first, and a retirement asks for the handover.
 */
@Component({
  selector: 'app-team-monthly-reviews',
  imports: [DatePipe, FirstLoadComponent, NgTemplateOutlet, StatusIndicatorComponent, ChangePreviewComponent, TeamMemberHandoverComponent],
  templateUrl: './team-monthly-reviews.html',
  styleUrl: './team-monthly-reviews.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamMonthlyReviewsComponent {
  private readonly http = inject(HttpClient);
  readonly workspaceId = input.required<string>();
  readonly members = input<readonly ReviewMember[]>([]);
  readonly verification = input<TemplateRef<unknown>>();
  readonly changed = output<void>();
  protected readonly lines = signal<ReviewLine[]>([]);
  private readonly retry = signal(0);
  protected readonly read = new ReadStatus(() => this.retry.update(count => count + 1));
  protected readonly error = signal('');
  protected readonly busy = signal('');
  protected readonly pending = signal<{ line: ReviewLine; proposal: ReviewProposal } | null>(null);
  protected readonly holders = computed(() => this.members().filter(member => member.serving));

  constructor() {
    effect(onCleanup => {
      const workspace = this.workspaceId();
      this.retry();
      this.read.reset(); this.pending.set(null);
      const call = this.http.get<ReviewLine[]>(`/api/workspaces/${encodeURIComponent(workspace)}/team-members/reviews`).subscribe({
        next: lines => { this.lines.set(Array.isArray(lines) ? lines : []); this.read.succeed(); },
        error: () => { this.lines.set([]); this.read.fail(); },
      });
      onCleanup(() => call.unsubscribe());
    });
  }

  protected name(id: string): string {
    return this.members().find(member => member.id === id)?.label ?? id;
  }

  protected open(line: ReviewLine): ReviewProposal[] {
    return line.proposals.filter(proposal => proposal.status === 'open');
  }

  protected decider(proposal: ReviewProposal): string {
    return proposal.addressedTo === 'owner' ? 'the Owner' : `${this.name(proposal.addressedTo)}, the team top, or the Owner`;
  }

  protected isPending(proposal: ReviewProposal): boolean {
    return this.pending()?.proposal.decisionId === proposal.decisionId;
  }

  /** A settings proposal previews the settings change; a model proposal its new category. */
  protected settingsRequest(line: ReviewLine, proposal: ReviewProposal): ChangePreviewRequest {
    return { kind: 'team-member', id: line.memberId, workspaceId: this.workspaceId(),
      change: { action: 'settings', ...(proposal.modelCategory ? { modelCategory: proposal.modelCategory } : {}) } };
  }

  protected async accept(line: ReviewLine, proposal: ReviewProposal, previewId: string, handover?: Handover): Promise<void> {
    const body = handover ? { successor: handover.successor, relations: handover.relations } : {};
    await this.decide(line, proposal, 'accept', body, previewId);
  }

  protected async decline(line: ReviewLine, proposal: ReviewProposal): Promise<void> {
    await this.decide(line, proposal, 'decline', {});
  }

  private async decide(line: ReviewLine, proposal: ReviewProposal, verb: 'accept' | 'decline', body: object, previewId?: string): Promise<void> {
    const team = line.projectId ? `/api/projects/${encodeURIComponent(line.projectId)}/team`
      : `/api/workspaces/${encodeURIComponent(this.workspaceId())}/team`;
    this.busy.set(proposal.decisionId); this.error.set('');
    try {
      await firstValueFrom(this.http.post(`${team}/proposals/${encodeURIComponent(proposal.decisionId)}/${verb}`, body,
        { headers: changePreviewHeaders(previewId) }));
      this.pending.set(null);
      this.lines.update(lines => lines.map(row => row.memberId !== line.memberId ? row : {
        ...row, proposals: row.proposals.map(entry => entry.decisionId === proposal.decisionId
          ? { ...entry, status: 'decided', choice: verb } : entry),
      }));
      this.changed.emit();
    } catch (failure) {
      this.error.set(stepUpMessage(failure, verb === 'accept' ? 'The proposal could not be accepted. Try again.'
        : 'The proposal could not be declined. Try again.'));
    } finally { this.busy.set(''); }
  }
}
