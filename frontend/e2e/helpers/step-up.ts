import type { StepUpAction, StepUpPurpose } from '../../src/app/models/step-up.model';

/** The purpose for one request sent without a query, as the Studio dialog states it. */
export function purposeOf(action: StepUpAction, path: string, body?: unknown, method = 'POST'): StepUpPurpose {
  return { action, method, path, query: '', body: body === undefined ? '' : JSON.stringify(body) };
}
