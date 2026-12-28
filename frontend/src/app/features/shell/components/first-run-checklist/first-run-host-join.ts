import type { HttpClient } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';
import type { AuthService } from '../../../../services/auth.service';
import { STEP_UP_ACTIONS, stepUpPurpose } from '../../../../models/step-up.model';
import { getPasskey } from '../../../../services/webauthn';
import { joinTokenErrorMessage, type HostJoinToken } from './first-run-checklist.models';

const JOIN_TOKENS = '/api/v1/management/host-join-tokens';

export async function requestHostJoin(
  http: HttpClient, auth: AuthService, request: { serverUrl: string; runnerName: string; role: 'coding' | 'review' },
  authenticatorCode: string | null,
): Promise<{ token: HostJoinToken | null; error: string | null }> {
  if (request.role === 'coding') {
    try {
      const authRoot = '/api/v1/studio/auth';
      const purpose = stepUpPurpose({ action: STEP_UP_ACTIONS.hostEnrollmentApprove, method: 'POST', url: JOIN_TOKENS, body: request });
      await firstValueFrom(auth.stepUp(authenticatorCode === null
        ? { passkey: await getPasskey(await firstValueFrom(auth.passkeyStepUpOptions(purpose, authRoot))) }
        : { code: authenticatorCode, purpose }, authRoot));
    } catch {
      return { token: null, error: 'Owner verification failed. Try a passkey or a new authenticator code.' };
    }
  }
  try {
    const token = await firstValueFrom(http.post<HostJoinToken>(JOIN_TOKENS, request));
    return { token, error: null };
  } catch (failure: unknown) {
    return { token: null, error: joinTokenErrorMessage(failure) };
  }
}
