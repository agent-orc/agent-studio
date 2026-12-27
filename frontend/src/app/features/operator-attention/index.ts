/** Operator attention list feature public API (AGT-3576). */
export { R3CountsService } from './services/r3-counts.service';
export { OperatorAttentionService } from './services/operator-attention.service';
export {
  attentionActionLabel,
  attentionAge,
  attentionCard,
  attentionClassOf,
  attentionTarget,
  groupAttention,
} from './models/operator-attention.model';
export type {
  AttentionClass,
  AttentionClassSpec,
  AttentionGroup,
  AttentionTarget,
  OperatorAttentionItem,
  OperatorAttentionResponse,
} from './models/operator-attention.model';
export { decisionTaskLink, evidenceHref, evidenceValue } from './decision-desk/decision-detail';
export type { DecisionDelivery, DecisionDetail, DecisionDetailQuery, DecisionTaskLink } from './decision-desk/decision-detail';
export { DecisionActionService, decisionErrorCode, staleDecision } from './decision-desk/decision-action.service';
