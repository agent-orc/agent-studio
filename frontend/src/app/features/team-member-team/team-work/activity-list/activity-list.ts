import { ChangeDetectionStrategy, Component, computed, input, signal } from '@angular/core';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { goalHref, teamHref } from '../../../../core/navigation/studio-route';
import { initial, type TeamMember, type TeamTarget } from '../../../../domain/team/team-brief';
import { dossierRoute } from '../../../../services/dossier-reference.util';
import { MemberPictureComponent } from '../../member-picture/member-picture';
import { momentStart, nextTryText, type WorkOutcome, type WorkResult } from '../team-work.model';

type Filter = 'all' | 'proposals' | 'problems';

const OUTCOMES: Readonly<Record<WorkOutcome, { tone: StatusTone; label: string }>> = {
  'waits-for-you': { tone: 'warning', label: 'Waits for you' },
  accepted: { tone: 'success', label: 'Accepted' },
  rejected: { tone: 'neutral', label: 'Rejected' },
  'nothing-to-do': { tone: 'neutral', label: 'Nothing to do' },
  failed: { tone: 'danger', label: 'Failed' },
};

const SHOWN: Readonly<Record<Filter, readonly WorkOutcome[]>> = {
  all: ['waits-for-you', 'accepted', 'rejected', 'nothing-to-do', 'failed'],
  proposals: ['waits-for-you', 'accepted', 'rejected'],
  problems: ['failed'],
};

/** What the members did, newest first, and what came of it. */
@Component({
  selector: 'app-work-activity-list',
  imports: [MemberPictureComponent, SegmentedControlComponent, StatusIndicatorComponent],
  templateUrl: './activity-list.html',
  styleUrl: './activity-list.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ActivityListComponent {
  readonly activity = input.required<readonly WorkResult[]>();
  readonly members = input.required<readonly TeamMember[]>();
  /** Address of the picture by member id; a member without one shows its first letter. */
  readonly portraits = input<ReadonlyMap<string, string>>(new Map());
  readonly now = input.required<Date>();
  readonly workspaceId = input.required<string>();
  readonly owner = input(false);

  protected readonly filter = signal<Filter>('all');
  protected readonly filters = [
    { value: 'all', label: 'All', testid: 'work-filter-all' },
    { value: 'proposals', label: 'Proposals', testid: 'work-filter-proposals' },
    { value: 'problems', label: 'Problems', testid: 'work-filter-problems' },
  ] as const;
  protected readonly empty = computed(() => !this.activity().length ? 'No member has worked yet.'
    : this.filter() === 'proposals' ? 'No proposal among the last results.' : 'No problem among the last results.');
  protected readonly rows = computed(() => this.activity().filter(row => SHOWN[this.filter()].includes(row.result)).map(row => {
    const name = this.members().find(member => member.id === row.member)?.name ?? 'A member';
    const outcome = OUTCOMES[row.result];
    return {
      id: `${row.at} ${row.member} ${row.target?.key ?? ''} ${row.text}`, at: row.at, when: momentStart(row.at, this.now()),
      name, initial: initial(name), portraitUrl: this.portraits().get(row.member), text: row.text, href: row.target ? targetHref(row.target) : null,
      memberHref: teamHref({ kind: 'team', teamMemberId: row.member, workspaceId: this.workspaceId() }),
      detail: [row.target?.title, row.reason, row.nextTryAt ? nextTryText(row.nextTryAt, this.now()) : '']
        .filter(Boolean).map(text => ` · ${text}`).join(''),
      outcome: row.result === 'waits-for-you' && !this.owner() ? { ...outcome, label: 'Waits for the owner' } : outcome,
    };
  }));
}

/** A document without an id is not in the published catalogue, so it has no page. */
function targetHref({ kind, project, key, id }: TeamTarget): string | null {
  switch (kind) {
    case 'goal': return goalHref({ projectName: project, goalKey: key });
    case 'document': return id ? dossierRoute(project, id) : null;
    default: return `#/tasks/${encodeURIComponent(key)}`;
  }
}
