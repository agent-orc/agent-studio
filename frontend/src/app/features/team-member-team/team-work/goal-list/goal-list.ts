import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { goalHref, teamHref } from '../../../../core/navigation/studio-route';
import { initial, momentText } from '../../../../domain/team/team-brief';
import { WORKSPACE_GOALS_ROUTE } from '../../goals-view/goals.model';
import { MemberButtonComponent } from '../../../member-menu';
import { MemberPictureComponent } from '../../member-picture/member-picture';
import { dayText, nameList, type WorkGoal, type WorkStep } from '../team-work.model';

const STATES: Readonly<Record<string, { tone: StatusTone; label: string }>> = {
  running: { tone: 'success', label: 'On track' },
  'at-risk': { tone: 'warning', label: 'At risk' },
  stalled: { tone: 'warning', label: 'Behind' },
  paused: { tone: 'neutral', label: 'Paused' },
  proposed: { tone: 'neutral', label: 'Not started' },
};

type StepMark = 'done' | 'missed' | 'current' | 'later';
const STEP_TEXT: Readonly<Record<StepMark, string>> = { done: 'Done', missed: 'Missed', current: 'Current step', later: 'Later' };

/** The goals of the team: who works on them, how far they are and what was said last. */
@Component({
  selector: 'app-work-goal-list',
  imports: [MemberButtonComponent, MemberPictureComponent, StatusIndicatorComponent],
  templateUrl: './goal-list.html',
  styleUrl: './goal-list.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class GoalListComponent {
  readonly goals = input.required<readonly WorkGoal[]>();
  /** Address of the picture by member id; a member without one shows its first letter. */
  readonly portraits = input<ReadonlyMap<string, string>>(new Map());
  readonly now = input.required<Date>();
  readonly workspaceId = input.required<string>();
  /** The person decides for the team, so a goal that waits for the owner waits for them. */
  readonly owner = input(false);

  /** Goals are drafted and published on the Goals page. */
  protected readonly goalsHref = computed(() =>
    teamHref({ kind: 'team', teamMemberId: WORKSPACE_GOALS_ROUTE, workspaceId: this.workspaceId() }));
  protected readonly rows = computed(() => this.goals().filter(goal => goal.kind === 'goal').map(goal => ({
    id: `${goal.project} ${goal.key}`, project: goal.project, lead: goal.lead?.member ? { id: goal.lead.member, name: goal.lead.name } : null, title: goal.title, href: goalHref({ projectName: goal.project, goalKey: goal.key }),
    state: this.state(goal), initial: initial(goal.lead?.name ?? goal.title), people: this.people(goal),
    portraitUrl: this.portraits().get(goal.lead?.member ?? ''),
    steps: steps(goal.stepList ?? [], this.now()),
    report: goal.lastReport?.text ?? 'No report yet.', foot: this.foot(goal),
  })));

  private state(goal: WorkGoal): { tone: StatusTone; label: string } {
    if (goal.state === 'waiting-for-owner') return { tone: 'warning', label: this.owner() ? 'Waits for you' : 'Waits for the owner' };
    return STATES[goal.state] ?? { tone: 'neutral', label: 'Unknown' };
  }

  /** What stands behind the name of a lead that is a member; any other name is part of it. */
  private people(goal: WorkGoal): string {
    const helpers = (goal.contributors ?? []).map(person => person.name);
    return [
      goal.lead?.member ? 'leads' : goal.lead ? `${goal.lead.name} leads` : 'Nobody leads yet',
      helpers.length ? `${nameList(helpers)} ${helpers.length === 1 ? 'helps' : 'help'}` : '',
      goal.due ? `due ${dayText(goal.due, this.now())}` : '',
    ].filter(Boolean).join(' · ');
  }

  private foot(goal: WorkGoal): string {
    const next = goal.waitsFor ?? goal.next;
    return [
      goal.lastReport ? `${goal.lastReport.by}, ${momentText(goal.lastReport.at, this.now())}` : '',
      next ? `Next: ${next}` : '',
    ].filter(Boolean).join(' · ');
  }
}

/** The first open step is the current one. */
function steps(list: readonly WorkStep[], now: Date): { index: number; title: string; date: string; mark: StepMark; text: string }[] {
  const current = list.findIndex(step => step.state !== 'reached' && step.state !== 'missed');
  return list.map((step, index) => {
    const mark = step.state === 'reached' ? 'done' : step.state === 'missed' ? 'missed' : index === current ? 'current' : 'later';
    return { index, title: step.title, mark, text: step.state === 'overdue' ? 'Late' : STEP_TEXT[mark],
      date: step.state === 'overdue' ? `${dayText(step.due, now)}, late` : dayText(step.due, now) };
  });
}
