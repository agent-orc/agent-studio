import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { cardStartText, cardStartTone } from '../../../models/decision-card-starts.model';
import { laneName } from '../../../models/lane-presentation';
import type { DecisionCardStarts, DocumentDecisionEntry } from '../../../models/project-docs.model';
import { evidenceValue, type DecisionDetail } from '../../operator-attention';
import type { DecideQuestion, DecideReply } from './decide-question';

interface StateWord { readonly tone: StatusTone; readonly label: string }
interface DecideEffectCard {
  readonly key: string;
  readonly title: string;
  /** What the answer did to the card, or where it stands now. */
  readonly state: StateWord | null;
}

/** What an answer sets in motion, for the page after it. */
export interface DecideEffect {
  readonly text: string;
  /** AGT-5557: how far the decision of a document is; null when the server does not say it. */
  readonly step: StateWord | null;
  /** The card or person that holds the decision up. */
  readonly heldBy: string | null;
  readonly cards: readonly DecideEffectCard[];
}

interface Progress { readonly step: StateWord; readonly heldBy: string | null; readonly cards: readonly DecideEffectCard[] }

const STEPS: Readonly<Record<string, StateWord>> = {
  decided: { tone: 'neutral', label: 'Decided' }, 'in-work': { tone: 'info', label: 'In work' },
  checked: { tone: 'success', label: 'Checked' }, live: { tone: 'success', label: 'Live' },
};
const CARD_KEY = /^[A-Z][A-Z0-9]*-\d+$/;

/** A card always appears with its title, never with its key. */
function cardTitle(card: { readonly title?: string | null }): string {
  return card.title?.trim() || 'A card without a title';
}

/** The cards that wait for the answer and are not finished, without the card that asks. */
export function waitingCards(question: DecideQuestion): readonly { readonly key: string; readonly title: string }[] {
  const waits = question.detail ? evidenceValue(question.detail.whatWaits) ?? [] : [];
  return waits.filter(card => !card.finished && card.key !== question.item.cardKey).map(card => ({ key: card.key, title: cardTitle(card) }));
}

function text(question: DecideQuestion, reply: DecideReply): string {
  const [choice] = reply.optionIds;
  switch (question.kind) {
    case 'card': case 'dossier':
      return reply.ownAnswer ? 'The team plans the next steps from your words.' : 'Your answer is saved. The team can go on with it.';
    case 'delivery': return choice === 'accept' ? 'The work is done. Its card is finished.' : 'A new round starts with your instruction.';
    case 'stuck': return 'The card goes on with your answer.';
    case 'approval': return choice === 'approve' ? 'The step may run once now.' : 'The step does not run.';
    case 'hire': return 'The new member joins the team.';
    case 'revert': return choice === 'revert' ? 'The earlier version comes back.' : 'Nothing changes.';
    default: return 'Your answer is saved.';
  }
}

/** The field `progress` of a confirmed decision, or null when the server does not send it. */
export function readProgress(entry: DocumentDecisionEntry | null | undefined): Progress | null {
  const progress = entry?.progress as { step?: unknown; cards?: unknown; heldBy?: unknown } | null | undefined;
  const step = typeof progress?.step === 'string' ? STEPS[progress.step] : undefined;
  if (!progress || !step) return null;
  const rows = (Array.isArray(progress.cards) ? progress.cards : []) as { key?: string; title?: string | null; lane?: string | null }[];
  const cards = rows.map((card, index): DecideEffectCard => ({ key: card.key ?? String(index), title: cardTitle(card),
    state: card.lane ? { tone: 'neutral', label: laneName(card.lane) } : null }));
  const holder = progress.heldBy as string | { key?: string; title?: string } | null | undefined;
  const name = typeof holder === 'string' ? holder : holder?.title ?? holder?.key;
  return { step, cards, heldBy: !name ? null : CARD_KEY.test(name) ? cards.find(card => card.key === name)?.title ?? null : name };
}

/** What the server said about an answer: the start of its cards, the settled question and the state of its document. */
export function decideEffect(question: DecideQuestion, reply: DecideReply, answer: {
  readonly starts?: DecisionCardStarts | null; readonly settled?: DecisionDetail | null; readonly entry?: DocumentDecisionEntry | null;
} = {}): DecideEffect {
  const progress = readProgress(answer.entry);
  const base = { text: text(question, reply), step: progress?.step ?? null, heldBy: progress?.heldBy ?? null };
  if (progress) return { ...base, cards: progress.cards };
  const started = answer.starts?.answers.find(row => row.decisionId === question.detail?.decisionId)?.cards ?? [];
  if (started.length > 0) return { ...base, cards: started.map(card =>
    ({ key: card.key, title: cardTitle(card), state: { tone: cardStartTone(card), label: cardStartText(card) } })) };
  const affected = answer.settled ? evidenceValue(answer.settled.recordedChoice)?.affectedCards ?? [] : [];
  const cards = affected.length > 0 ? affected.map(card => ({ key: card.key, title: cardTitle(card) }))
    : ['card', 'dossier'].includes(question.kind) ? waitingCards(question) : [];
  return { ...base, cards: cards.map(card => ({ ...card, state: null })) };
}
