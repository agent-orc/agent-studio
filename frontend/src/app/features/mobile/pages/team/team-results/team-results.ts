import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';
import { MobileStateComponent } from '../../../kit/mobile-state/mobile-state';
import { sentenceStart } from '../../../models/decide-item';
import { initial, momentText, targetPath, type TeamMember, type TeamResult } from '../../../models/team-brief';

/** Results of members, newest first: what was done, by whom, when, and what it is about. */
@Component({
  selector: 'app-mobile-team-results',
  imports: [MobileLinkDirective, MobileStateComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './team-results.html',
  styleUrl: './team-results.scss',
})
export class TeamResultsComponent {
  readonly results = input.required<readonly TeamResult[]>();
  /** Names the member of each result; without members the rows carry no name. */
  readonly members = input<readonly TeamMember[]>([]);

  protected readonly rows = computed(() => this.results().map(result => {
    const name = this.members().find(member => member.id === result.member)?.name ?? null;
    return {
      result, name, initial: name ? initial(name) : null, when: sentenceStart(momentText(result.at, new Date())),
      path: result.target ? targetPath(result.target) : null,
    };
  }));
}
