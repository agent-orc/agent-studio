import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { CardStatement } from '../../models/card-team.model';

export interface StateText {
  tone: StatusTone;
  label: string;
}

/** The state of a statement in words, shared by the card page and the chat beside it (AGT-5870). */
export function statementText(statement: Pick<CardStatement, 'state' | 'objections'>): StateText {
  switch (statement.state) {
    case 'fits': return { tone: 'success', label: 'Fits' };
    case 'objection': return { tone: 'warning', label: statement.objections > 1 ? `Fits, ${statement.objections} objections` : 'Fits, one objection' };
    case 'does-not-fit': return { tone: 'danger', label: 'Does not fit' };
    case 'waits': return { tone: 'neutral', label: 'Waits' };
  }
}
