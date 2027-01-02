import type { TaskDetailPane } from '../core/navigation/task-detail-pane';
import type { CardStatement } from './card-team.model';

/**
 * The part of a card a chat message is about (AGT-5860). Mirrors the backend
 * `OrchestratorContextFocus`: the server checks it against the card and
 * refuses what does not belong to it.
 */
export type CardFocus =
  | { kind: 'tab'; tab: TaskDetailPane }
  | { kind: 'file'; tab: TaskDetailPane; path: string; commit?: string }
  | { kind: 'line'; tab: TaskDetailPane; path: string; line: number; commit: string }
  | { kind: 'picture'; tab: TaskDetailPane; pictureId: string };

/** What a tab tells the chat when the person selects a file, a line or a picture. */
export type CardSelection =
  | { kind: 'file'; path: string; commit?: string }
  | { kind: 'line'; path: string; line: number; commit: string }
  | { kind: 'picture'; pictureId: string; caption: string };

/** The open card page as the chat beside it needs it. */
export interface CardChatView {
  taskKey: string;
  taskId: string;
  watchPath: string;
  /** The Agent works on the card now. */
  running: boolean;
  tab: TaskDetailPane;
  /** Null: the question is about the whole card. */
  focus: CardFocus | null;
  /** The name the "About" chip shows; null with {@link focus}. */
  about: string | null;
  /** Agent role that answers on this tab when the person chose nobody. */
  roleId: string;
  /** Suggested questions of the tab whose data exists, best first. */
  questions: readonly string[];
  /** What an empty conversation begins with: the first objection, then the review lead (AGT-5870). */
  opening: readonly CardStatement[];
  askAboutWholeCard: () => void;
}
