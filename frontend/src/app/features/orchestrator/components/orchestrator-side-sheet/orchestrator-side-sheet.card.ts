import { computed, inject, signal, type Signal } from '@angular/core';
import type { ChatQueuedFollowUp, ChatSubmitEvent } from 'coding-agent-chat/core';
import { orchestratorContextErrorMessage } from './orchestrator-context-key.util';
import type { OrchestratorThreadTimeline } from './orchestrator-thread-timeline';
import type { CardChatView, CardFocus } from '../../../../models/card-focus.model';
import type { CardStatement } from '../../../../models/card-team.model';
import type { ContinueMode, ContinueTaskResponse } from '../../../../models/task.model';
import { CardChatService } from '../../../../services/card-chat.service';
import { TaskService } from '../../../../services/task.service';
import { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import type { PageContext } from '../../../../models/page-context.model';
import type { OrchestratorChatTurn } from '../../models/orchestrator.model';

/** What the side sheet lends the card mode. */
interface CardChatHost {
  embedded: Signal<boolean>;
  pageContext: Signal<PageContext | null>;
  effectiveJobKey: Signal<string | null>;
  contextKey: Signal<string | null>;
  turns: Signal<readonly OrchestratorChatTurn[]>;
  queued: Signal<readonly ChatQueuedFollowUp[]>;
  sending: Signal<boolean>;
  loading: Signal<boolean>;
  /** The Agent is the recipient of the next message. */
  toAgent: () => boolean;
  submit: (event: ChatSubmitEvent) => void;
  followUp: (item: ChatQueuedFollowUp) => void;
}

interface AgentMessage {
  contextKey: string;
  card: CardChatView;
  text: string;
}

const REASON = 'Message from the chat beside the card';

/**
 * AGT-5860: the side sheet beside a card page. Suggested questions go out as
 * ordinary messages to the named recipient. A message to the Agent takes the
 * card's existing continue route: a running Agent gets it as a steer, and a
 * new round starts only after the person asked for it and confirmed.
 * Create it in an injection context.
 */
export class CardChat {
  /** The open card page when this conversation is the one of its card. */
  readonly view: Signal<CardChatView | null>;
  /** The tab's questions nobody asked in this conversation yet. */
  readonly questions: Signal<readonly string[]>;
  /** What the team says, while nothing is written here yet. It is shown, never stored as a message. */
  readonly opening: Signal<readonly CardStatement[]>;
  private readonly offers = signal<ReadonlyMap<string, AgentMessage>>(new Map());
  private readonly tasks = inject(TaskService);
  private readonly page = inject(CardChatService).view;
  private readonly confirm = inject(ConfirmDialogService);
  private sequence = 0;

  constructor(private readonly host: CardChatHost, private readonly timeline: OrchestratorThreadTimeline) {
    this.view = computed(() => {
      const card = this.page();
      return card && !host.embedded() && !host.pageContext() && host.effectiveJobKey() === card.taskKey ? card : null;
    });
    this.opening = computed(() => host.loading() || host.turns().length > 0 || timeline.turns(host.contextKey()).length > 0
      ? [] : this.view()?.opening ?? []);
    this.questions = computed(() => {
      const asked = new Set([...host.turns(), ...timeline.turns(host.contextKey())]
        .filter(turn => turn.role === 'user').map(turn => turn.text.trim()));
      for (const item of host.queued()) asked.add(item.text.trim());
      return (this.view()?.questions ?? []).filter(question => !asked.has(question));
    });
  }

  ask(text: string): void {
    if (this.host.sending()) this.host.followUp({ id: `question-${Date.now()}`, text });
    else this.host.submit({ text, attachments: [] });
  }

  /** Takes a message for the Agent; false leaves it to the conversation. */
  takeForAgent(contextKey: string, text: string, images: number): boolean {
    const card = this.view();
    if (!card || !this.host.toAgent()) return false;
    const message = { contextKey, card, text };
    const at = new Date().toISOString();
    this.timeline.updateTurns(contextKey, turns => [...turns, { id: this.id('message'), ts: at, role: 'user', text }]);
    if (images > 0) {
      this.report(message, 'Not sent to the Agent', 'The Agent cannot receive pictures from the chat. Send the text alone, or ask a team member about the picture.', true);
    } else if (card.running) {
      void this.hand(message, 'steer');
    } else {
      const id = this.report(message, 'The Agent is not working on this card', 'Nothing has started. A new round begins only when you ask for it.', false,
        'Start a new round with it');
      this.offers.update(offers => new Map(offers).set(id, message));
    }
    return true;
  }

  offersRound(eventId: string): boolean {
    return this.offers().has(eventId);
  }

  /** The person clicked "Start a new round with it"; false when the event is not one of ours. */
  startRound(eventId: string): boolean {
    const message = this.offers().get(eventId);
    if (!message) return false;
    void this.confirmRound(eventId, message);
    return true;
  }

  private async confirmRound(eventId: string, message: AgentMessage): Promise<void> {
    const confirmed = await this.confirm.confirm({
      title: 'Start a new round?',
      message: `The Agent works on ${message.card.taskKey} again, with your message as its instruction.`,
      detail: message.text,
      confirmLabel: 'Start a new round',
      kind: 'primary',
    });
    if (!confirmed || !this.offers().has(eventId)) return;
    this.offers.update(offers => new Map([...offers].filter(([id]) => id !== eventId)));
    await this.hand(message, 'continue');
  }

  private hand(message: AgentMessage, mode: ContinueMode): Promise<void> {
    return new Promise(done => {
      this.tasks.continueJob(message.card.taskId, agentPrompt(message.text, message.card.focus), message.card.watchPath,
        undefined, undefined, undefined, mode, undefined, REASON).subscribe({
        next: response => {
          const [summary, detail] = outcome(response, mode);
          this.report(message, summary, detail);
          this.tasks.refresh(true);
          done();
        },
        error: (error: unknown) => {
          this.report(message, mode === 'steer' ? 'The Agent did not get the message' : 'The round was not started',
            orchestratorContextErrorMessage(error, 'Studio refused it without a reason.'), true);
          done();
        },
      });
    });
  }

  private report(message: AgentMessage, summary: string, detail: string, failed = false, actionLabel?: string): string {
    const id = this.id('agent');
    this.timeline.appendEvent(message.contextKey, {
      id, kind: 'task', timestamp: new Date().toISOString(), summary, detail,
      ...(failed ? { severity: 'error' as const } : {}), ...(actionLabel ? { actionLabel } : {}),
    });
    return id;
  }

  private id(kind: string): string {
    return `card-${kind}:${Date.now()}-${++this.sequence}`;
  }
}

function outcome(response: ContinueTaskResponse, mode: ContinueMode): [string, string] {
  if (response.status === 'saved') return ['Message saved on the card', 'Move the card to Ready to run it.'];
  if (mode === 'steer') return ['The Agent has your message', 'It reads it with its next step.'];
  return response.status === 'started'
    ? ['The Agent started a new round', 'It works with your message as its instruction.']
    : ['A new round is queued', 'The card moved to Ready. The Agent starts when it is its turn.'];
}

/** The Agent has no context envelope, so its message names what the person looked at. */
function agentPrompt(text: string, focus: CardFocus | null): string {
  switch (focus?.kind) {
    case 'file': return `${text}\n\nAbout the file ${focus.path}.`;
    case 'line': return `${text}\n\nAbout ${focus.path}, line ${focus.line} (commit ${focus.commit}).`;
    case 'picture': return `${text}\n\nAbout the picture ${focus.pictureId}.`;
    default: return text;
  }
}
