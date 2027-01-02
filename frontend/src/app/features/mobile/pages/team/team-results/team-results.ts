import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { MobileFaceComponent } from '../../../kit/mobile-face/mobile-face';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';
import { MobileStateComponent } from '../../../kit/mobile-state/mobile-state';
import { sentenceStart } from '../../../../decide';
import { momentText, roleId, targetPath, type TeamMember, type TeamResult } from '../../../models/team-brief';

/** Results of members, newest first: what was done, by whom, when, and what it is about. */
@Component({
  selector: 'app-mobile-team-results',
  imports: [MobileFaceComponent, MobileLinkDirective, MobileStateComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './team-results.html',
  styleUrl: './team-results.scss',
})
export class TeamResultsComponent {
  readonly results = input.required<readonly TeamResult[]>();
  /** Names the member of each result; without members the rows carry no name and no face. */
  readonly members = input<readonly TeamMember[]>([]);

  protected readonly rows = computed(() => this.results().map(result => {
    const member = this.members().find(candidate => candidate.id === result.member);
    return {
      result, member: member ? { name: member.name, face: roleId(member.role) } : null,
      when: sentenceStart(momentText(result.at, new Date())),
      path: result.target ? targetPath(result.target) : null,
    };
  }));
}
