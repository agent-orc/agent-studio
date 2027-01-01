import { ChangeDetectionStrategy, Component, computed, input, signal } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { MobileFaceComponent } from '../../../kit/mobile-face/mobile-face';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';
import { MobileStateComponent } from '../../../kit/mobile-state/mobile-state';
import { MobileTalkButtonComponent } from '../../../kit/mobile-talk-button/mobile-talk-button';
import { chiefOfStaff, memberTopic, talkPerson, teamTopic } from '../../../models/talk-topic';
import {
  lastRunText, memberRole, memberState, permissionState, roleId, sessionText, type TeamBrief, type TeamResult,
} from '../../../models/team-brief';
import { TeamResultsComponent } from '../team-results/team-results';

/** Results shown before "Show more". */
const FIRST_RESULTS = 5;

/** The tab People: who works on what, the permission of the team, and what the team did. */
@Component({
  selector: 'app-mobile-team-people',
  imports: [MobileFaceComponent, MobileLinkDirective, MobileStateComponent, MobileTalkButtonComponent, StatusIndicatorComponent, TeamResultsComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './team-people.html',
  styleUrl: './team-people.scss',
})
export class TeamPeopleComponent {
  readonly brief = input.required<TeamBrief>();
  protected readonly all = signal(false);

  protected readonly members = computed(() => {
    const now = new Date();
    return this.brief().members.map(member => ({ member, person: talkPerson(member) })).map(({ member, person }) => ({
      member, topic: person && memberTopic(person, member, this.brief(), now), face: roleId(member.role), role: memberRole(member), stopped: member.state === 'working' ? null : memberState(member),
      text: sessionText(member) ?? lastRunText(member, now), path: ['member', member.id],
    }));
  });
  protected readonly teamTopic = computed(() => {
    const person = chiefOfStaff(this.brief());
    return person && teamTopic(person, this.brief(), new Date());
  });
  protected readonly permission = computed(() => permissionState(this.brief().team, new Date()));
  protected readonly results = computed<readonly TeamResult[]>(() => {
    const { activity } = this.brief();
    return this.all() ? activity : activity.slice(0, FIRST_RESULTS);
  });
  protected readonly more = computed(() => this.brief().activity.length - this.results().length);
}
