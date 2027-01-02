import { Directive, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { takeUntilDestroyed, toObservable } from '@angular/core/rxjs-interop';
import { catchError, debounceTime, map, of, switchMap } from 'rxjs';
import { ChatComponent } from 'coding-agent-chat/composer';
import { PublicDemoModeService } from '../../../../services/public-demo-mode.service';
import { CardChatService } from '../../../../services/card-chat.service';
import { TaskService } from '../../../../services/task.service';
import { OrchestratorComposerModelService } from '../../state/orchestrator-composer-model.service';
import { draftMentions, recipientChip, recipientMentionCandidates } from '../../chat-recipient';
import { AGENT_RECIPIENT, cardMembers, cardRecipient } from '../../card-recipient';
import { CardRecipientStore } from '../../state/card-recipient.store';
import type { CardChatView } from '../../../../models/card-focus.model';
import type { ChatModelRoute, ChatRecipientResponse } from '../../models/orchestrator.model';

/** Wait this long after the last keystroke before asking who would answer. */
export const RECIPIENT_PREVIEW_DEBOUNCE_MS = 250;

interface RecipientChoice {
  /** Member instance id, or null for the Studio chat. */
  participantId: string | null;
  /** First `@handle` of the draft when the choice was made; typing another one hands routing back to the text. */
  anchor: string | null;
}

/**
 * TM-5: who answers the side sheet's `<cac-chat>` before the person sends.
 * Asks the AGT-5098 recipient preview route when the draft or the context
 * changes (debounced) and exposes the chip, its reason and the `@` list for
 * the composer bindings. A recipient chosen in the chip, or a completed
 * `@` mention, overrides the preview for the next send; the host puts
 * {@link forSend} into the send body and calls {@link sent} once it is
 * accepted.
 *
 * AGT-5166: it also tells the composer model which conversation is open and
 * the chat model of the member the next message goes to, so the footer shows
 * the conversation's switch, else that member's model.
 *
 * AGT-5860: beside a card page the recipient comes from the tab's role or from
 * the person's choice for that card. A handle in the text still wins.
 */
@Directive({
  selector: 'cac-chat[appChatRecipient]',
  exportAs: 'chatRecipient',
  host: {
    '(input)': 'draftEdited()',
    '[class.is-recipient-warning]': 'warning()',
  },
})
export class OrchestratorChatRecipientDirective {
  /** Context key of the open chat; null while the sheet is closed. */
  readonly contextKey = input.required<string | null>({ alias: 'appChatRecipient' });
  readonly recipientContextKind = input<'task' | 'workbench' | 'project'>('project');
  /** Transcript length: a stored member reply changes who continues the conversation. */
  readonly recipientTranscript = input(0);
  /** The card page beside the chat; null keeps the recipient of the conversation. */
  readonly recipientCard = input<CardChatView | null>(null);

  private readonly chat = inject(ChatComponent);
  private readonly tasks = inject(TaskService);
  private readonly publicDemo = inject(PublicDemoModeService);
  private readonly composerModel = inject(OrchestratorComposerModelService);
  private readonly cardChoices = inject(CardRecipientStore);
  private readonly cardChat = inject(CardChatService);
  private readonly draft = signal('');
  private readonly choice = signal<RecipientChoice | null>(null);
  private sending: RecipientChoice | null = null;
  readonly preview = signal<ChatRecipientResponse | null>(null);

  readonly candidates = computed(() => recipientMentionCandidates(this.preview(), this.recipientContextKind()));
  private readonly chip = computed(() => recipientChip(this.preview(), this.recipientContextKind(), this.draft()));
  /** The card's team for the recipient list; the Agent is not one of them. */
  readonly cardMembers = computed(() => cardMembers(this.preview()));
  /** Who is addressed beside a card; undefined leaves it to the text or to Studio. */
  private readonly addressedBesideCard = computed(() => {
    const card = this.recipientCard();
    if (!card || draftMentions(this.draft()).length > 0) return undefined;
    return cardRecipient(card.roleId, this.cardMembers(), this.cardChoices.choiceFor(card.taskKey));
  });
  readonly recipient = computed(() => {
    const choice = this.choice();
    if (!choice) {
      const addressed = this.addressedBesideCard();
      return addressed === undefined ? this.chip().recipient : addressed;
    }
    return choice.participantId ? this.candidates().find(candidate => candidate.id === choice.participantId) ?? null : null;
  });
  /** AGT-5166: the chat model of the member the next message goes to; null for the Studio chat. */
  readonly chatModel = computed<ChatModelRoute | null>(() => {
    const id = this.recipient()?.id;
    const preview = this.preview();
    if (!id || !preview) return null;
    const members = [preview.recipient, preview.successor, ...preview.candidates];
    return members.find(member => member?.instanceId === id)?.chatModel ?? null;
  });
  /** The message goes to the Agent that builds the card, not into the conversation. */
  readonly agent = computed(() => this.recipient()?.id === AGENT_RECIPIENT.id);
  readonly reason = computed(() => this.choice() ? 'chosen for the next message' : this.chip().reason);
  readonly warning = computed(() => !this.choice() && this.addressedBesideCard() === undefined && this.chip().warning);

  constructor() {
    this.chat.recipientChanged.subscribe(change => this.choose(change.participantId));
    // A completed mention switches the recipient at once (decision TM-D2 option A).
    this.chat.mentionInserted.subscribe(change => {
      this.draft.set(this.chat.draftText);
      this.choose(change.participantId);
    });
    this.chat.submitMessage.subscribe(() => this.draft.set(''));
    this.chat.followUpQueued.subscribe(() => this.draft.set(''));

    effect(() => {
      const key = this.contextKey();
      untracked(() => this.composerModel.openConversation(key));
    });
    effect(() => {
      const route = this.chatModel();
      const name = this.recipient()?.name ?? null;
      untracked(() => this.composerModel.setMember(route, name));
    });

    effect(() => {
      this.contextKey();
      untracked(() => {
        this.choice.set(null);
        this.preview.set(null);
        this.draft.set(this.chat.draftText);
      });
    });

    // AGT-5870: "Ask" on the card page names the recipient like a choice in the list.
    effect(() => {
      const card = this.recipientCard();
      if (!card || !this.cardChat.asked()) return;
      untracked(() => {
        const memberId = this.cardChat.takeAsked(card.taskKey);
        if (memberId) this.chooseForCard(memberId);
      });
    });

    const request = computed(() => ({ key: this.contextKey(), draft: this.draft(), turns: this.recipientTranscript() }));
    toObservable(request).pipe(
      debounceTime(RECIPIENT_PREVIEW_DEBOUNCE_MS),
      // The read-only public demo refuses every POST with a toast; it cannot send either.
      switchMap(({ key }) => !key || !/^(project|task|workbench):/.test(key) || this.publicDemo.readOnly()
        ? of({ key, preview: null }) :
        this.tasks.previewOrchestratorChatRecipient(key, this.chat.draftText).pipe(
          // The chat stands beside every card: a reply without candidates must not take the page down with it.
          map(preview => ({ key, preview: preview?.candidates ? preview : null })),
          // Without the preview the backend still resolves the recipient on send; the chip stays hidden.
          catchError(() => of({ key, preview: null })),
        )),
      takeUntilDestroyed(),
    ).subscribe(({ key, preview }) => {
      if (key === this.contextKey()) this.preview.set(preview);
    });
  }

  /** The person typed: a new first `@handle` replaces an earlier choice. */
  draftEdited(): void {
    const text = this.chat.draftText;
    this.draft.set(text);
    const choice = this.choice();
    if (choice && (draftMentions(text)[0]?.toLowerCase() ?? null) !== choice.anchor) this.choice.set(null);
  }

  /** The send body's `recipient`: the chosen recipient, or undefined to let the backend resolve it. */
  forSend(): { instanceId: string | null } | undefined {
    this.sending = this.choice();
    if (this.sending) return { instanceId: this.sending.participantId };
    const addressed = this.addressedBesideCard();
    return addressed === undefined ? undefined : { instanceId: addressed?.id ?? null };
  }

  /** The person's choice beside a card stays for that card. */
  chooseForCard(participantId: string | null): void {
    const card = this.recipientCard();
    if (!card) return;
    this.choice.set(null);
    this.cardChoices.choose(card.taskKey, participantId);
  }

  /** The message went out: its choice applied to that message only. */
  sent(): void {
    if (this.sending && this.choice() === this.sending) this.choice.set(null);
    this.sending = null;
  }

  private choose(participantId: string | null): void {
    this.choice.set({ participantId, anchor: draftMentions(this.chat.draftText)[0]?.toLowerCase() ?? null });
  }
}
