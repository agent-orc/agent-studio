/**
 * Dossier reader (UI-1): the Report and Decisions workspace shared by concept
 * cards and Documents, and the one decision state API of a Dossier.
 */
export { DossierReportWorkspaceComponent } from './components/dossier-report-workspace/dossier-report-workspace';
export { DossierReportFrameComponent, type ReportReading } from './components/dossier-report-frame/dossier-report-frame';
export { DossierDecisionRailComponent } from './components/dossier-decision-rail/dossier-decision-rail';
export { DossierDeciderService } from './state/dossier-decider.service';
export { dossierDecisionDesk } from './state/dossier-decision-desk';
export { DossierDecisionStateStore } from './state/dossier-decision-state.store';
export {
  WorkbenchDecisionDraftStore,
  type WorkbenchDecisionDraftCard,
} from './state/workbench-decision-draft.store';
export {
  DECISION_OWNER,
  allConfirmed,
  changedQuestion,
  decisionCounts,
  decisionStates,
  reportResponses,
  type DecisionState,
} from './models/decision-state.model';
