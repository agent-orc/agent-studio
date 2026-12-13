/**
 * Legacy entry point (frontend layering F02, layout choice A). The hash
 * segment model lives in core/navigation; this adapter keeps the old path
 * for consumers that cannot move yet (features/team-member-team).
 */
export { withRouteSegment } from '../core/navigation/url-hash.util';
