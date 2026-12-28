import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { withRouteSegment } from '../../../../../core/navigation/url-hash.util';
import { PublicDemoModeService } from '../../../../../services/public-demo-mode.service';
import { TaskService } from '../../../../../services/task.service';
import { OrchestratorChatSessionsStore, unavailableReason, type FollowUpSendBody } from '../../../../orchestrator';
import { SubAppLeaveGuard } from '../../../services/sub-app-leave-guard';
import { askBody, cannotAnswer, isOpen, pageExcerpt, projectChat, type AskedMember, type PreparedAnswer, type RoundAsk } from '../../models/round-ask';
import type { SourceContext } from '../../models/round-page';
import type { RoundProject } from '../../models/round-project';
import { RoundAskService } from '../../services/round-ask.service';
import { RoundAskItemComponent } from '../round-ask-item/round-ask-item';

/** The person types a question to the member of the page; the member answers in the project chat and here. */
@Component({
  selector: 'app-round-ask',
  imports: [RoundAskItemComponent],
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

  readonly member = input.required<AskedMember>();
  readonly project = input.required<RoundProject>();
  /** What the member says on this page. */
  readonly sentence = input.required<string>();
  /** The prepared questions opened so far. */
  readonly opened = input.required<readonly PreparedAnswer[]>();

  private readonly chat = computed(() => projectChat(this.project()));
  protected readonly preview = rxResource({
    params: () => this.demo.readOnly() ? undefined : { chat: this.chat(), member: this.member().id },
    stream: ({ params }) => this.tasks.previewOrchestratorChatRecipient(params.chat, ''),
  });
  /** Why nobody can ask here; null while the member can answer or it is not known yet. */
  protected readonly refusal = computed(() => {
    if (this.demo.readOnly()) return 'The public demo takes no questions.';
    return this.preview.hasValue() ? cannotAnswer(this.preview.value(), this.member(), reason => unavailableReason(reason, 'project')) : null;
  });
  protected readonly asks = computed(() => this.service.of(this.chat(), this.member().id));
  protected readonly draft = computed(() => this.service.draft(this.chat(), this.member().id));
  protected readonly canAsk = computed(() => this.draft().trim().length > 0 && !this.asks().some(isOpen));

  // The lanes of the cards the answers name.
  private readonly lanes = rxResource({
    params: () => [...new Set(this.asks().flatMap(ask => ask.reply?.mark?.sources ?? [])
      .filter(source => source.kind === 'card').map(source => source.ref))].sort().join(' ') || undefined,
    stream: ({ params }) => this.tasks.getReferenceStatuses(params.split(' ')),
  });
  protected readonly context = computed<SourceContext>(() => ({
    project: this.project(), memberId: this.member().id, cards: this.lanes.hasValue() ? this.lanes.value() : [],
  }));

  protected write(event: Event): void {
    this.service.write(this.chat(), this.member().id, (event.target as HTMLTextAreaElement).value);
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
    this.service.write(this.chat(), this.member().id, '');
    this.send(this.body(text));
  }

  /** The person takes the handover a member proposed; the server finds the next member in the offer. */
  protected goOn(reply: { readonly text: string; readonly turnId: string }): void {
    this.send({ ...this.body(reply.text), recipient: undefined, handover: { turnId: reply.turnId } });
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
    return askBody(text, this.member(), this.project(), pageExcerpt(this.member().name, this.sentence(), this.opened()));
  }

  private send(body: FollowUpSendBody): void {
    void this.service.ask(this.chat(), this.member(), body);
  }
}
