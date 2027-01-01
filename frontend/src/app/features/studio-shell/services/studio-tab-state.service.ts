/**
 * Legacy entry point (frontend layering F02, layout choice A). Persisted tab
 * state lives in core/navigation; this adapter keeps the old path for
 * consumers that cannot move yet (features/team-member-team). It re-exports
 * the same root singleton, so both paths share one tab list.
 */
export { StudioTabStateService } from '../../../core/navigation/studio-tab-state.service';
