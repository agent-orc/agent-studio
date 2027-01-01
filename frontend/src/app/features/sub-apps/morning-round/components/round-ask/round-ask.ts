import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { map } from 'rxjs';
import { LoadingSurfaceComponent, PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { withRouteSegment } from '../../../../../core/navigation/url-hash.util';
import { PublicDemoModeService } from '../../../../../services/public-demo-mode.service';
import { TaskService } from '../../../../../services/task.service';
import { OrchestratorChatSessionsStore, unavailableReason, type FollowUpSendBody } from '../../../../orchestrator';
import { SubAppLeaveGuard } from '../../../services/sub-app-leave-guard';
import { askBody, cannotAnswer, isOpen, projectChat, teamAsked, type AskedMember, type RoundAsk } from '../../models/round-ask';
import { ALL } from '../../models/round-address';
import type { SourceContext } from '../../models/round-page';
import type { RoundProject } from '../../models/round-project';
import { RoundTeamQuestions } from '../../services/round-team-questions';
import { RoundTeamAnswersComponent } from '../round-team-answers/round-team-answers';
import { RoundAskService } from '../../services/round-ask.service';
import { RoundAskItemComponent, type Continued } from '../round-ask-item/round-ask-item';

/**
 * The person types a question to the member of the page, who answers in the project chat and here. On the
 * start page the chief of staff answers for the team, or the Studio chat while no chief of staff can.
 */
@Component({
  selector: 'app-round-ask',
  imports: [LoadingSurfaceComponent, PendingButtonDirective, RoundAskItemComponent, RoundTeamAnswersComponent],
  providers: [RoundTeamQuestions],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-ask.html',
  styleUrl: './round-ask.scss',
})
export class RoundAskComponent {
  private readonly tasks = inject(TaskService);
  private readonly demo = inject(PublicDemoModeService);
  private readonly sessions = inject(OrchestratorChatSessionsStore);
  private readonly guard = inject(SubAppLeaveGuard);
  private readonly service = inject(RoundAskService);
  protected readonly questions = inject(RoundTeamQuestions);

  readonly member = input.required<AskedMember>();
  readonly project = input.required<RoundProject>();
  /** What the page says; the member reads it with the question. Null while it loads, and nothing is sent then. */
  readonly excerpt = input.required<string | null>();

  private readonly chat = computed(() => projectChat(this.project()));
  protected readonly preview = rxResource({
    params: () => this.demo.readOnly() ? undefined : { chat: this.chat(), member: this.member().id },
    stream: ({ params }) => this.tasks.previewOrchestratorChatRecipient(params.chat, '').pipe(map(answer => {
      // An answer of another shape is a failed read; read in the template it would stop the whole page.
      if (!Array.isArray(answer?.candidates)) throw new Error('The answer names no candidates.');
      return answer;
    })),
  });
  protected readonly team = computed(() => this.member().page === ALL);
  private readonly unable = computed(() => this.preview.hasValue()
    ? cannotAnswer(this.preview.value(), this.member(), reason => unavailableReason(reason, 'project')) : null);
  /** Why nobody can ask here; null while somebody can answer or it is not known yet. */
  protected readonly refusal = computed(() => {
    if (this.demo.readOnly()) return 'The public demo takes no questions.';
    return this.team() ? null : this.unable();
  });
  /** The preview gives the hint. The server checks availability again before the first turn. */
  private readonly recipient = computed(() => this.team() && this.unable() ? teamAsked(null) : this.member());
  protected readonly hint = computed(() => {
    const project = this.project().name;
    if (!this.team()) return `${this.member().name} answers in the chat of ${project}.`;
    const lead = this.recipient().id ? this.member().name : 'The Studio chat';
    return `${lead} answers first and chooses who else can help. They answer one at a time.`;
  });
  protected readonly asks = computed(() => this.service.of(this.chat(), this.member().page));

  constructor() {
    this.questions.watch(() => this.team() && !this.demo.readOnly() ? this.chat() : null);
  }

  protected readonly draft = computed(() => this.service.draft(this.chat(), this.member().page));
  protected readonly submitting = computed(() => {
    const command = this.questions.pending();
    return !!command && 'text' in command;
  });
  protected readonly canAsk = computed(() => this.excerpt() !== null && this.draft().trim().length > 0 && !this.asks().some(isOpen)
    && (!this.team() || !this.questions.restoring() && !this.questions.busy() && !this.questions.question()?.running));

  // The lanes of the cards the answers name.
  private readonly lanes = rxResource({
    params: () => [...new Set([...this.asks().flatMap(ask => ask.reply?.mark?.sources ?? []),
      ...(this.questions.question()?.answers.flatMap(answer => answer.mark?.sources ?? []) ?? [])]
      .filter(source => source.kind === 'card').map(source => source.ref))].sort().join(' ') || undefined,
    stream: ({ params }) => this.tasks.getReferenceStatuses(params.split(' ')),
  });
  protected readonly context = computed<SourceContext>(() => ({
    project: this.project(), memberId: this.team() ? '' : this.member().id ?? '', cards: this.lanes.hasValue() ? this.lanes.value() : [],
  }));

  protected write(event: Event): void {
    this.service.write(this.chat(), this.member().page, (event.target as HTMLTextAreaElement).value);
  }

  protected onEnter(event: Event): void {
    const key = event as KeyboardEvent;
    if (key.shiftKey || key.isComposing) return;
    key.preventDefault();
    this.ask();
  }

  protected ask(): void {
    if (!this.canAsk()) return;
    const text = this.draft();
    if (this.team()) {
      const chat = this.chat();
      const page = this.member().page;
      this.questions.send({ text, navigationContext: this.body(text).navigationContext }, () => {
        if (this.service.draft(chat, page) === text) this.service.write(chat, page, '');
      });
      return;
    }
    this.service.write(this.chat(), this.member().page, '');
    this.send(this.member(), this.body(text));
  }

  /** The person takes the handover a member proposed; the server finds the next member in the offer. */
  protected goOn({ text, turnId, to }: Continued): void {
    this.send({ ...this.member(), ...to }, { ...this.body(text), recipient: undefined, handover: { turnId } });
  }

  protected lastOf(ask: RoundAsk): boolean {
    return this.service.isLast(ask);
  }

  /** The Studio opens at the board of the project with this chat beside it. */
  protected openChat(): void {
    this.guard.run(() => {
      this.sessions.requestOpen(this.chat());
      window.location.hash = withRouteSegment(window.location.hash, `/projects/${encodeURIComponent(this.project().id)}/board`);
    });
  }

  private body(text: string): FollowUpSendBody {
    return askBody(text, this.recipient(), this.project(), this.excerpt() ?? '');
  }

  private send(to: AskedMember, body: FollowUpSendBody): void {
    void this.service.ask(this.chat(), to, body);
  }
}
