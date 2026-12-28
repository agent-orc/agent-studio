import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { MobileSheetComponent } from '../../../../../components/mobile-sheet/mobile-sheet';
import { OWNER_CHECK_TEXT, type DecideQuestion } from '../../../../decide';
import { MemberButtonComponent } from '../../../../member-menu';
import { MobileFaceComponent } from '../../../kit/mobile-face/mobile-face';
import { TeamBriefService } from '../../../services/team-brief.service';
import { roleId } from '../../../models/team-brief';
import { adviceOf, dueText, waitsOf, whyYou } from '../models/decide-text';

/** Why the person is asked, what waits for the answer and until when, and who recommends what. A row nobody knows is left out. */
@Component({
  selector: 'app-mobile-decide-context',
  imports: [MemberButtonComponent, MobileFaceComponent, MobileSheetComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './decide-context.html',
  styleUrl: './decide-context.scss',
})
export class DecideContextComponent {
  readonly question = input.required<DecideQuestion>();

  private readonly team = inject(TeamBriefService);
  protected readonly waitsOpen = signal(false);
  protected readonly checkText = OWNER_CHECK_TEXT;
  protected readonly why = computed(() => whyYou(this.question()));
  protected readonly checkHref = computed(() => this.question().item.ownerReason?.checkHref ?? null);
  protected readonly waits = computed(() => waitsOf(this.question()));
  protected readonly due = computed(() => dueText(this.question().item, new Date()));
  protected readonly advice = computed(() => {
    const advice = adviceOf(this.question(), this.team.brief()?.members ?? []);
    const { project, projectName } = this.question().item;
    return advice && { ...advice, face: advice.member && {
      id: advice.member.id, name: advice.member.name, role: roleId(advice.member.role), workspaceId: advice.member.workspaceId, project: project ?? projectName } };
  });

  constructor() {
    // The name behind a recommendation comes from the team; without it the recommendation stands alone.
    if (!this.team.brief()) void this.team.load();
  }
}
