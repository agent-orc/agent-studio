import { ChangeDetectionStrategy, Component, computed, effect, inject, input, output, signal, untracked } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import type { ChatComponent } from 'coding-agent-chat/composer';
import type { ChatSubmitEvent } from 'coding-agent-chat/core';
import type { Observable } from 'rxjs';
import { formatTokenCostUsd } from '../../../../domain/tokens/token-cost-tooltip.util';
import { TaskService } from '../../../../services/task.service';
import { opinionChoiceLabel, ownerDecisionLabel, placedOpinionGroups } from '../../chat-opinion';
import type { ChatOpinionGroup, ChatOpinionPreview, OrchestratorChatTurn } from '../../models/orchestrator.model';
import { OrchestratorChatTurnStreamStore } from '../../state/orchestrator-chat-turn-stream.store';
import type { OrchestratorChatRecipientDirective } from '../orchestrator-side-sheet/orchestrator-side-sheet.recipient';

/** What a confirmation starts: an opinion on a stored answer, or a new question for both members. */
type OpinionStart =
  | { kind: 'answer'; turnId: string }
  /** `message` is null for the composer's draft, which stays there until it is sent. */
  | { kind: 'ask'; message: ChatSubmitEvent | null };

const COMMAND = /^\/second-opinion(?:\s+([\s\S]*))?$/;

/** Member answers a second opinion can start on, oldest first. */
export function answersForOpinion(
  turns: readonly OrchestratorChatTurn[], groups: readonly ChatOpinionGroup[],
): OrchestratorChatTurn[] {
  // An exchange whose giver gave no verdict may be asked again.
  const taken = new Set(groups.filter(group => group.kind === 'answer'
    && !(group.state === 'done' && group.outcome === 'pending' && !group.overridden && group.opinions[0]?.verdict))
    .map(group => group.answerTurnId));
  return turns.filter(turn => turn.role === 'orchestrator' && !!turn.memberInstanceId && !turn.opinion
    && !turn.errorMessage && turn.metadata?.status !== 'stopped' && !taken.has(turn.id));
}

/** The newest exchange, and earlier ones that still wait for something. */
export function currentOpinionGroups(groups: readonly ChatOpinionGroup[]): ChatOpinionGroup[] {
  return groups.filter((group, index) => index === groups.length - 1 || group.state !== 'done'
    || (group.canOverride && !group.choice));
}

/**
 * Second opinions of the side sheet (AGT-5103): asks for one on a member's answer or together with a
 * new question, states the turn count and estimated cost before anything starts, continues an
 * interrupted exchange and takes the owner's own choice. The answers read in the conversation's
 * opinion group; the team decision coordinator owns the outcome and its record.
 */
@Component({
  selector: 'app-orchestrator-chat-opinions',
  standalone: true,
  imports: [PendingButtonDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './orchestrator-chat-opinions.component.html',
  styleUrl: './orchestrator-chat-opinions.component.scss',
})
export class OrchestratorChatOpinionsComponent {
  private readonly tasks = inject(TaskService);

  readonly turns = input.required<readonly OrchestratorChatTurn[]>();
  readonly groups = input.required<readonly ChatOpinionGroup[]>();
  readonly contextKey = input.required<string | null>();
  readonly composer = input<ChatComponent>();
  readonly recipients = input<OrchestratorChatRecipientDirective>();
  /** A turn runs, so a new question has to wait. */
  readonly sending = input(false);
  /** Emitted when an exchange changed, so the host reads the transcript again. */
  readonly changed = output<void>();
  /** A question typed after `/second-opinion`; the host sends it while {@link asking} is true. */
  readonly ask = output<ChatSubmitEvent>();

  readonly answers = computed(() => answersForOpinion(this.turns(), this.groups()));
  readonly shown = computed(() => currentOpinionGroups(placedOpinionGroups(this.turns(), this.groups())));
  private readonly chosenAnswer = signal<string | null>(null);
  readonly answer = computed(() =>
    this.answers().find(turn => turn.id === this.chosenAnswer()) ?? this.answers().at(-1) ?? null);

  readonly pending = signal<{ start: OpinionStart; preview: ChatOpinionPreview } | null>(null);
  /** The request that runs, so its own button shows the wait: `opinion`, `override` or `resume:<decision id>`. */
  readonly action = signal<string | null>(null);
  readonly busy = computed(() => this.action() !== null);
  readonly error = signal<string | null>(null);
  /** Decision id whose override form is open. */
  readonly overriding = signal<string | null>(null);
  readonly choice = signal('');
  readonly reason = signal('');

  /** True while this component hands a question to the host, which then asks both members. */
  asking = false;

  readonly choiceLabel = opinionChoiceLabel;
  readonly ownerLabel = ownerDecisionLabel;

  constructor() {
    inject(OrchestratorChatTurnStreamStore).opinionUpdated.pipe(takeUntilDestroyed()).subscribe(key => {
      if (key === this.contextKey()) this.changed.emit();
    });
    effect(() => {
      this.contextKey();
      untracked(() => {
        this.pending.set(null);
        this.overriding.set(null);
        this.chosenAnswer.set(null);
        this.error.set(null);
        this.action.set(null);
      });
    });
  }

  /** `/second-opinion` asks about the latest member answer; with text it asks a new question. */
  command(event: ChatSubmitEvent): boolean {
    const match = COMMAND.exec(event.text.trim());
    if (!match) return false;
    const text = match[1]?.trim();
    if (text) this.prepare({ kind: 'ask', message: { ...event, text } });
    else {
      const latest = this.answers().at(-1);
      if (latest) this.prepare({ kind: 'answer', turnId: latest.id });
      else this.error.set('There is no team member answer to ask a second opinion on. Add a question after /second-opinion.');
    }
    return true;
  }

  askOnAnswer(): void {
    const answer = this.answer();
    if (answer) this.prepare({ kind: 'answer', turnId: answer.id });
  }

  /** The composer's "Ask with second opinion": the draft stays in the composer until it is confirmed. */
  askWithDraft(): void {
    if (this.composer()?.draftText.trim()) this.prepare({ kind: 'ask', message: null });
    else this.error.set('Write your question first, then ask with a second opinion.');
  }

  chooseAnswer(turnId: string): void {
    this.chosenAnswer.set(turnId);
    this.pending.set(null);
  }

  answerLabel(turn: OrchestratorChatTurn): string {
    const text = turn.text.replace(/\s+/g, ' ').trim();
    return `${turn.memberHandle ?? 'Team member'}: ${text.length > 60 ? `${text.slice(0, 59)}…` : text}`;
  }

  private prepare(start: OpinionStart): void {
    const key = this.contextKey();
    if (!key || this.busy()) return;
    this.error.set(null);
    this.pending.set(null);
    if (start.kind === 'ask' && this.sending()) {
      this.fail('Wait for the running answer before you ask with a second opinion.', start);
      return;
    }
    this.action.set('opinion');
    const body = start.kind === 'answer' ? { turnId: start.turnId }
      : { text: start.message?.text ?? this.composer()?.draftText ?? '', recipient: this.recipients()?.forSend() };
    this.tasks.previewChatOpinion(key, body).subscribe({
      next: preview => {
        if (this.contextKey() !== key) return;
        this.action.set(null);
        // Without a giver nothing starts: the backend answers with the message the chat shows.
        if (preview.unavailable) this.run(start);
        else this.pending.set({ start, preview });
      },
      error: err => { if (this.contextKey() === key) this.fail(errorText(err), start); },
    });
  }

  confirm(): void {
    const pending = this.pending();
    if (!pending || this.busy()) return;
    this.pending.set(null);
    this.run(pending.start);
  }

  cancel(): void {
    const start = this.pending()?.start;
    this.pending.set(null);
    this.restore(start);
  }

  resume(group: ChatOpinionGroup): void {
    this.request(`resume:${group.decisionId}`, key => this.tasks.startChatOpinion(key, group.answerTurnId,
      group.kind === 'proposal' ? group.decisionId : undefined));
  }

  private run(start: OpinionStart): void {
    if (start.kind === 'answer') {
      this.request('opinion', key => this.tasks.startChatOpinion(key, start.turnId));
      return;
    }
    if (this.sending()) {
      this.fail('Wait for the running answer before you ask with a second opinion.', start);
      return;
    }
    this.asking = true;
    try {
      // The composer hands over its draft with its images, like Enter does.
      if (start.message) this.ask.emit(start.message);
      else this.composer()?.onSubmit(new Event('submit'));
    } finally {
      this.asking = false;
    }
  }

  /** The exchange started no turn: the chat shows why, and the question returns to the composer. */
  notStarted(text: string): void {
    this.composer()?.insertDraftLine(text);
    this.changed.emit();
  }

  // --- Owner's choice -----------------------------------------------------------------------

  openOverride(group: ChatOpinionGroup): void {
    this.error.set(null);
    this.choice.set(this.otherOptions(group)[0]?.id ?? '');
    this.reason.set('');
    this.overriding.set(group.decisionId);
  }

  otherOptions(group: ChatOpinionGroup): readonly { id: string; label: string }[] {
    return group.options.filter(option => option.id !== group.choice);
  }

  saveOverride(group: ChatOpinionGroup): void {
    const reason = this.reason().trim();
    if (!reason || !this.choice()) return;
    this.request('override', key => this.tasks.overrideChatOpinion(key, group.decisionId,
      { expectedSteps: group.expectedSteps, choice: this.choice(), reason }), () => this.overriding.set(null));
  }

  // --- Text ---------------------------------------------------------------------------------

  turnsText({ minTurns, maxTurns }: ChatOpinionPreview): string {
    const count = `${minTurns} member ${minTurns === 1 ? 'turn' : 'turns'}`;
    return maxTurns > minTurns ? `Starts ${count}, or ${maxTurns} if the verdicts differ.` : `Starts ${count}.`;
  }

  costText({ estimatedCost: cost }: ChatOpinionPreview): string {
    if (!cost) return 'Estimated cost: not available.';
    const text = (value: number) => cost.currency === 'USD' ? formatTokenCostUsd(value) : `${value.toFixed(2)} ${cost.currency}`;
    const [min, max] = [text(cost.min), text(cost.max)];
    return `Estimated cost: ${min === max ? min : `${min} to ${max}`}.`;
  }

  stateText(group: ChatOpinionGroup): string {
    const count = [...group.opinions, group.decision].filter(answer => answer?.turnId).length;
    const turns = `${count} member ${count === 1 ? 'turn' : 'turns'}`;
    if (group.state === 'running') return `Second opinion is running · ${turns} so far`;
    if (group.state === 'interrupted') return `Second opinion was interrupted · ${turns} so far`;
    const outcome = group.outcome === 'agree' ? 'The verdicts agree' : group.outcome === 'dissent' ? 'The verdicts differ' : 'No comparison';
    return `${outcome} · ${turns}`;
  }

  decisionHref(id: string): string {
    return '#/decisions/' + encodeURIComponent(id);
  }

  // --- Requests -----------------------------------------------------------------------------

  private request(action: string, send: (contextKey: string) => Observable<unknown>, done?: () => void): void {
    const key = this.contextKey();
    if (!key || this.busy()) return;
    this.action.set(action);
    this.error.set(null);
    send(key).subscribe({
      next: () => {
        if (this.contextKey() !== key) return;
        this.action.set(null);
        done?.();
        this.changed.emit();
      },
      error: err => {
        if (this.contextKey() !== key) return;
        this.fail(errorText(err));
        this.changed.emit();
      },
    });
  }

  private fail(message: string, start?: OpinionStart): void {
    this.action.set(null);
    this.error.set(message);
    this.restore(start);
  }

  /** A question typed as a command goes back to the composer when nothing was sent. */
  private restore(start?: OpinionStart): void {
    if (start?.kind === 'ask' && start.message) this.composer()?.insertDraftLine(start.message.text);
  }
}

function errorText(err: { error?: { error?: string } | null; message?: string } | null): string {
  return err?.error?.error || err?.message || 'The second opinion could not be started.';
}
