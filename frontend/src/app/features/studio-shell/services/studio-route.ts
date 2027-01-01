/**
 * Legacy entry point (frontend layering F02, layout choice A). Studio hash
 * routing lives in core/navigation; this adapter keeps the old path for
 * consumers that cannot move yet (features/team-member-team and
 * features/decision-records).
 */
export { magazineHref, teamHref } from '../../../core/navigation/studio-route';
