import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { teamHref } from '../../../../core/navigation/studio-route';
import { initial, type TeamMember } from '../../../../domain/team/team-brief';
import { MemberPictureComponent } from '../../member-picture/member-picture';
import { clockText, type WorkSession } from '../team-work.model';

/** The sessions that run now and the next ones of the week. */
@Component({
  selector: 'app-work-next-list',
  imports: [MemberPictureComponent],
  templateUrl: './next-list.html',
  styleUrl: './next-list.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class NextListComponent {
  readonly sessions = input.required<readonly WorkSession[]>();
  readonly members = input.required<readonly TeamMember[]>();
  /** Address of the picture by member id; a member without one shows its first letter. */
  readonly portraits = input<ReadonlyMap<string, string>>(new Map());
  readonly now = input.required<Date>();
  readonly workspaceId = input.required<string>();

  protected readonly rows = computed(() => this.sessions().map(session => {
    const name = this.members().find(member => member.id === session.member)?.name ?? 'A member';
    return {
      id: `${session.member} ${session.at} ${session.kind} ${session.target ?? ''}`, at: session.at, running: session.running,
      name, initial: initial(name), portraitUrl: this.portraits().get(session.member), when: when(session, this.now()), text: subject(session, this.now()),
      href: teamHref({ kind: 'team', teamMemberId: session.member, workspaceId: this.workspaceId() }),
    };
  }));
}

/** "Now", "08:00" for today, else the weekday; a time that has passed waits for a free place. */
function when(session: WorkSession, now: Date): string {
  const at = new Date(session.at);
  if (session.running) return 'Now';
  if (at <= now) return 'Soon';
  return at.toDateString() === now.toDateString() ? clockText(at) : at.toLocaleDateString('en-GB', { weekday: 'short' });
}

const SUBJECTS: Readonly<Record<WorkSession['kind'], readonly [plain: string, link: string]>> = {
  'goal-check': ['Checks a goal', 'Checks the goal'],
  'weekly-look': ['Weekly look', 'Weekly look at'],
  'regular-look': ['Regular look', 'Regular look at'],
  'second-try': ['Second try', 'Second try:'],
  asked: ['Asked by a person', 'Asked by a person:'],
};

/** "Weekly look at Agent Studio", with the time when the first column shows only the day. */
function subject(session: WorkSession, now: Date): string {
  const [plain, link] = SUBJECTS[session.kind] ?? SUBJECTS['regular-look'];
  const target = session.kind === 'goal-check' ? `“${session.target}”` : session.target;
  const text = session.target ? `${link} ${target}` : plain;
  const at = new Date(session.at);
  return session.running || at <= now || at.toDateString() === now.toDateString() ? text : `${text}, ${clockText(at)}`;
}
