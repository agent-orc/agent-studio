/** Operator attention list feature public API (AGT-3576). */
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
export { DecisionDeskComponent } from './decision-desk/decision-desk';
export type { DecisionTaskLink } from './decision-desk/decision-detail';
