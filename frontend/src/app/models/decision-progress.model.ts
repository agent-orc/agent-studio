import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { DecisionProgressStep } from './project-docs.model';

/** The four steps of a confirmed answer (AGT-5557), in their order. The goal page, the Dossier reader and the phone name them alike. */
export const DECISION_STEPS: readonly { readonly id: DecisionProgressStep; readonly label: string; readonly tone: StatusTone }[] = [
  { id: 'decided', label: 'Decided', tone: 'neutral' },
  { id: 'in-work', label: 'In work', tone: 'info' },
  { id: 'checked', label: 'Checked', tone: 'success' },
  { id: 'live', label: 'Live', tone: 'success' },
];

/** The place of a step, from 0; a step this version does not know counts as decided. */
export function decisionStepIndex(step: DecisionProgressStep): number {
  return Math.max(0, DECISION_STEPS.findIndex(candidate => candidate.id === step));
}
