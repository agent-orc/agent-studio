import type { StudioIconName } from '@studio/ui/components/studio-icon/studio-icon.component';
import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { ArticlePattern, DocumentColumn, WorkbenchStatus } from './project-docs.model';

/**
 * One name and one tone per document state, from one source.
 *
 * The state labels come from the backend's document lifecycle map (AGT-4766):
 * each kind keeps its own state names and every state belongs to one of the
 * five board columns (Draft, Proposed, In delivery, Current, Archived). The
 * list, its cards, the Explorer rail and the reference chip read the label the
 * server sends; none of them keeps a copy of the map.
 */
export interface DossierPresentationInput {
  status: WorkbenchStatus | string;
  phase?: string | null;
  valid?: boolean;
  pattern?: ArticlePattern | null;
  /** The stored state's product label from the server, for example `In delivery` or `Open`. */
  stateLabel?: string | null;
  column?: DocumentColumn | null;
}

type DocumentColumnInput = Partial<Pick<DossierPresentationInput, 'column' | 'status' | 'valid'>>;

/**
 * The board column of a document. The server sends it from the lifecycle
 * map; a payload without it (an older server, a recorded fixture) is placed by
 * its system status, the way the server reads a record without a kind.
 * Invalid descriptors have no column.
 */
export function documentColumn(item: DocumentColumnInput): DocumentColumn | null {
  if (item.valid === false) return null;
  if (item.column) return item.column;
  switch (item.status) {
    case 'draft': return 'draft';
    case 'decision-pending': return 'proposed';
    case 'active':
    case 'decided': return 'in-delivery';
    case 'documented': return 'current';
    case 'archived': return 'archived';
    default: return null;
  }
}

export function dossierStatusLabel(item: DossierPresentationInput): string {
  if (item.valid === false) return 'Needs attention';
  return item.stateLabel || humanize(item.status);
}

const DOCUMENT_COLUMN_TONES: Readonly<Record<DocumentColumn, StatusTone>> = {
  draft: 'neutral',
  proposed: 'warning',
  'in-delivery': 'info',
  current: 'success',
  archived: 'neutral',
};

/**
 * One status tone per board column (AGT-3403, AGT-4766), shared by the
 * reference chip, the Explorer rail, the overview card and the viewer header.
 * An invalid document needs attention whatever its state; a document without a
 * column reads neutral.
 */
export function dossierStatusTone(item: DocumentColumnInput): StatusTone {
  if (item.valid === false) return 'danger';
  const column = documentColumn(item);
  return column ? DOCUMENT_COLUMN_TONES[column] : 'neutral';
}

/**
 * The tooltip of the `check` badge: why the cards, decisions and review
 * suggest another state than the stored one. Null when they agree.
 */
export function documentStateCheckDetail(item: {
  stateCheck?: boolean;
  derivedReason?: string | null;
  derivedStateLabel?: string | null;
}): string | null {
  if (!item.stateCheck) return null;
  return `${item.derivedReason ?? 'The facts differ'}. Suggested state: ${item.derivedStateLabel ?? 'unknown'}.`;
}

function humanize(value: string): string {
  const words = value.replaceAll('-', ' ');
  return words.charAt(0).toUpperCase() + words.slice(1);
}

/** The kind label of the Dossier list (AGT-4761): the kind id in sentence case, or null when unset. */
export function dossierKindLabel(kind: string | null | undefined): string | null {
  const value = kind?.trim();
  return value ? value.charAt(0).toUpperCase() + value.slice(1) : null;
}

/** Presentation-variant glyph: UI dossiers read as a surface, concepts as a document. */
export function dossierPatternIcon(pattern: ArticlePattern | null | undefined): StudioIconName {
  return pattern === 'ui' ? 'grid' : 'book';
}

/**
 * A promoted card's place in its Dossier: `Planned card 2 of 3`, or `Planned card 2` when
 * the card predates the recorded slice count. Null for a card without a slice.
 */
export function dossierSlicePosition(
  dossier: { implementationIndex?: number | null; implementationCount?: number | null } | null | undefined,
): string | null {
  const index = dossier?.implementationIndex;
  if (index == null || index < 0) return null;
  const count = dossier?.implementationCount;
  return count != null && count > index ? `Planned card ${index + 1} of ${count}` : `Planned card ${index + 1}`;
}
