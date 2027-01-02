import { DatePipe, TitleCasePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { teamMemberReasonLabel } from '../team-member-reasons';
import type { TeamMemberSheetSession } from '../team-member-team-view/team-member-team.model';

/** A failure in this history is a warning, not an acute danger (docs/quality/design/status-indicator.md). */
const TONES: Partial<Record<string, StatusTone>> = { claimed: 'running', completed: 'success', failed: 'warning' };

/** The newest sessions of a member with the reasons why no host ran them (AGT-5416). */
@Component({
  selector: 'app-team-member-sessions',
  standalone: true,
  imports: [DatePipe, TitleCasePipe, StatusIndicatorComponent],
  templateUrl: './team-member-sessions.html',
  styleUrl: './team-member-sessions.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamMemberSessionsComponent {
  readonly sessions = input.required<readonly TeamMemberSheetSession[]>();
  protected readonly reasonLabel = teamMemberReasonLabel;
  /** The end reason is left out when a refused answer or the last skip reason already says it. */
  protected readonly rows = computed(() => this.sessions().map(session => {
    const reasonText = session.reasonText ?? (session.reason && teamMemberReasonLabel(session.reason));
    const since = session.waitingSinceUtc;
    return {
      ...session,
      reasonText,
      endReason: session.reason === session.noCalls.at(-1)?.reason
        || session.reason === 'response-schema-invalid' && session.refusedAnswers?.length ? null : reasonText,
      waitingSince: since ? { atUtc: since,
        format: since.slice(0, 4) === new Date().toISOString().slice(0, 4) ? 'd MMMM' : 'd MMMM y' } : null,
    };
  }));
  protected readonly tone = (state: string): StatusTone => TONES[state] ?? 'neutral';
}
