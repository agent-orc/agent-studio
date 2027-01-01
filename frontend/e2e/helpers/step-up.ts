import { expect, type APIRequestContext, type APIResponse } from '@playwright/test';
import type { StepUpAction, StepUpPurpose } from '../../src/app/models/step-up.model';
import { totp } from './totp';

/** The purpose for one request sent without a query, as the Studio dialog states it. */
export function purposeOf(action: StepUpAction, path: string, body?: unknown, method = 'POST'): StepUpPurpose {
  return { action, method, path, query: '', body: body === undefined ? '' : JSON.stringify(body) };
}

/**
 * Registers an authenticator for the signed-in Owner of `api` and returns a
 * sender for writes that need a second factor: each call confirms exactly its
 * request with an unused recovery code, then sends it.
 */
export async function ownerWithSecondFactor(api: APIRequestContext, headers: Record<string, string> = {}) {
  const started = await api.post('/api/auth/totp/start', { headers });
  expect(started.ok(), await started.text()).toBeTruthy();
  const secret = (await started.json()).secret as string;
  const registered = await api.post('/api/auth/totp/confirm', { headers, data: { code: totp(secret) } });
  expect(registered.ok(), await registered.text()).toBeTruthy();
  const recoveryCodes = (await registered.json()).recoveryCodes as string[];
  return { secret, recoveryCodes, confirmed: confirmedWith(api, recoveryCodes, headers) };
}

/** The sender of `ownerWithSecondFactor` for an Owner whose recovery codes the spec already holds. */
function confirmedWith(api: APIRequestContext, recoveryCodes: string[], headers: Record<string, string> = {}) {
  return async (action: StepUpAction, path: string, data: unknown, method: 'POST' | 'PUT' = 'POST'): Promise<APIResponse> => {
    const code = recoveryCodes.pop();
    const stepUp = await api.post('/api/auth/step-up', { headers, data: { code, purpose: purposeOf(action, path, data, method) } });
    expect(stepUp.ok(), await stepUp.text()).toBeTruthy();
    return api.fetch(path, { method, headers, data });
  };
}
