export const PRESENTATION_PROPOSAL = 'member.presentation.set';

/** AGT-5580: one value of the look and voice a member proposes to change for itself. Null means not set. */
interface PresentationValueChange { field: string; label: string; before: string | null; after: string | null }

export function presentationChanges(args: unknown): readonly PresentationValueChange[] {
  const changes = (args as { changes?: unknown } | null | undefined)?.changes;
  return Array.isArray(changes) ? changes as PresentationValueChange[] : [];
}

export const presentationDecisionUrl = (recordId: string): string => `/api/decision-records/${encodeURIComponent(recordId)}`;
