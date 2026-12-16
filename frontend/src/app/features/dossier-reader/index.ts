/**
 * Dossier reader (UI-1): the Report and Decisions workspace shared by concept
 * cards and Documents, and the one decision state API of a Dossier.
 */
export { DossierReportWorkspaceComponent } from './components/dossier-report-workspace/dossier-report-workspace';
export { DossierDecisionStateStore } from './state/dossier-decision-state.store';
export {
  WorkbenchDecisionDraftStore,
  type WorkbenchDecisionDraftCard,
} from './state/workbench-decision-draft.store';
export {
  DECISION_OWNER,
  allConfirmed,
  decisionCounts,
  decisionStates,
  type DecisionState,
} from './models/decision-state.model';
