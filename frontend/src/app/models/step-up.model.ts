import type { HttpClient } from '@angular/common/http';
import type { Observable } from 'rxjs';

/**
 * The catalogued actions a second-factor confirmation can be given for. The
 * ids are those of `StepUpActions` in the backend; `StepUpPurposeGuardTests`
 * keeps both lists the same.
 */
export const STEP_UP_ACTIONS = {
  factorRemove: 'factor.remove',
  deviceRequests: 'device.requests',
  deviceMark: 'device.mark',
  deviceRemove: 'device.remove',
  roleBindingRemove: 'role-binding.remove',
  sessionRevoke: 'session.revoke',
  authenticatorAdd: 'factor.authenticator.add',
  passkeyAdd: 'factor.passkey.add',
  hostEnrollmentApprove: 'host-enrollment.approve',
  standingGrantIssue: 'standing-grant.issue',
  standingGrantRenew: 'standing-grant.renew',
  teamGrantsRenew: 'team-grants.renew',
  teamGrantDurationChange: 'team-grants.duration',
  operatorSignInConfirm: 'operator-sign-in.confirm',
  operatorBatchDecide: 'operator-batch.decide',
  operatorApprovalDecide: 'operator-approval.decide',
  sessionLimitsChange: 'operator-session-limits.change',
  agentLifetimeLimitChange: 'operator-agent.lifetime-limit',
  operatorClassRearm: 'operator-class.rearm',
  confirmationLevelChange: 'confirmation-level.change',
  breakGlassCredentialIssue: 'break-glass.credential.issue',
  breakGlassWindowOpen: 'break-glass.window.open',
  teamMemberChange: 'team-member.change',
  operatorFamilyEnable: 'operator-family.enable',
  routeChangeConfirm: 'route-change.confirm',
  runnerCapacityChange: 'runner-capacity.change',
  developStopLift: 'develop-stop.lift',
  greenDeployReleaseSet: 'project.green-deploy-release.set',
  benchRunStart: 'bench-run.start',
  apiTokenCreate: 'api-token.create',
  serviceAccountCreate: 'service-account.create',
  serviceAccountTokenCreate: 'service-account.token.create',
  roleBindingAdd: 'role-binding.add',
  groupMembersAdd: 'group.members.add',
  operatorAgentCreate: 'operator-agent.create',
  operatorSessionStart: 'operator-session.start',
  operatorSessionRenew: 'operator-session.renew',
  userCreate: 'user.create',
  userInvite: 'user.invite',
  userAccessWiden: 'user.access.widen',
  userPasswordReset: 'user.password.reset',
  runnerEnrollmentCreate: 'runner-enrollment.create',
  runnerCredentialIssue: 'runner.credential.issue',
  runnerProjectsAdd: 'runner.projects.add',
  runnerRenewalEnable: 'runner.renewal.enable',
} as const;

export type StepUpAction = typeof STEP_UP_ACTIONS[keyof typeof STEP_UP_ACTIONS];

/** A request as it is sent: the confirmation admits this method, address and body only. */
export interface StepUpRequestContent {
  readonly method: string;
  readonly url: string;
  readonly body?: unknown;
  readonly confirmationId?: string;
  readonly exactBody?: string;
}

/** Sends exactly the content a confirmation was given for. */
export function sendConfirmed<T>(http: HttpClient, content: StepUpRequestContent): Observable<T> {
  return http.request<T>(content.method, content.url, { body: content.body });
}

/** One action a person confirms: the sentence the dialog shows and the request the confirmation admits. */
export interface StepUpTarget extends StepUpRequestContent {
  readonly action: StepUpAction;
  readonly sentence: string;
}

/** The purpose as the step-up request states it. Studio computes the digest from it. */
export interface StepUpPurpose {
  readonly action: StepUpAction;
  readonly method: string;
  readonly path: string;
  readonly query: string;
  readonly confirmationId?: string;
  readonly body: string;
}

export function stepUpPurpose(target: Omit<StepUpTarget, 'sentence'>): StepUpPurpose {
  const url = new URL(target.url, location.origin);
  return {
    action: target.action, method: target.method.toUpperCase(), path: url.pathname, query: url.search,
    // The same text HttpClient sends for this body.
    ...target.confirmationId && { confirmationId: target.confirmationId },
    body: target.exactBody ?? (target.body === null || target.body === undefined ? '' : JSON.stringify(target.body)),
  };
}
