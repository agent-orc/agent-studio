import type { DocumentColumn, WorkbenchStatus } from '../project-docs.model';

/**
 * Test fixture: the state fields the backend's document lifecycle map sends
 * for a document without a kind (AGT-4766). Specs build list items from a
 * stored status; the app itself always reads these fields from the server.
 */
const STATES: Partial<Record<WorkbenchStatus, { state: string; stateLabel: string; column: DocumentColumn }>> = {
  draft: { state: 'draft', stateLabel: 'Draft', column: 'draft' },
  'decision-pending': { state: 'proposed', stateLabel: 'Proposed', column: 'proposed' },
  active: { state: 'in-delivery', stateLabel: 'In delivery', column: 'in-delivery' },
  decided: { state: 'in-delivery', stateLabel: 'In delivery', column: 'in-delivery' },
  documented: { state: 'current', stateLabel: 'Current', column: 'current' },
  archived: { state: 'archived', stateLabel: 'Archived', column: 'archived' },
};

export function serverDocumentState(status: WorkbenchStatus): {
  state: string | null;
  stateLabel: string | null;
  column: DocumentColumn | null;
} {
  return STATES[status] ?? { state: null, stateLabel: null, column: null };
}
