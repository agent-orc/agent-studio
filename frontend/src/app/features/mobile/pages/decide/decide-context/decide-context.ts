import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { MobileSheetComponent } from '../../../../../components/mobile-sheet/mobile-sheet';
import { OWNER_CHECK_TEXT, type DecideQuestion } from '../../../../decide';
import { MemberButtonComponent } from '../../../../member-menu';
import { MobileFaceComponent } from '../../../kit/mobile-face/mobile-face';
import { MobileTalkButtonComponent } from '../../../kit/mobile-talk-button/mobile-talk-button';
import { questionTopic, talkPerson } from '../../../models/talk-topic';
import { TeamBriefService } from '../../../services/team-brief.service';
import { roleId } from '../../../models/team-brief';
import { adviceOf, adviserOf, dueText, waitsOf, whyYou } from '../models/decide-text';

/** Why the person is asked, what waits for the answer and until when, and who recommends what. A row nobody knows is left out. */
@Component({
  selector: 'app-mobile-decide-context',
  imports: [MemberButtonComponent, MobileFaceComponent, MobileSheetComponent, MobileTalkButtonComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './decide-context.html',
  styleUrl: './decide-context.scss',
})
export class DecideContextComponent {
  readonly question = input.required<DecideQuestion>();
  /** An answer is on its way, so the page must stay. */
  readonly locked = input(false);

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
  /** The member who recommends an answer can explain it. */
  protected readonly topic = computed(() => {
    const question = this.question();
    const member = adviserOf(question, this.team.brief()?.members ?? []);
    const person = talkPerson(member, member?.chat, question.item.projectName);
    return person && questionTopic(person, question, { why: this.why(), waits: this.waits()?.text ?? null, due: this.due() });
  });

  constructor() {
    // The name behind a recommendation comes from the team; without it the recommendation stands alone.
    if (!this.team.brief()) void this.team.load();
  }
}
