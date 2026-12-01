import type { HttpClient } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';
import type { AuthService } from '../../../../services/auth.service';
import { getPasskey } from '../../../../services/webauthn';
import type { HostJoinToken } from './first-run-checklist.models';

export async function requestHostJoin(
  http: HttpClient, auth: AuthService, request: { serverUrl: string; runnerName: string; role: 'coding' | 'review' },
  authenticatorCode: string | null,
): Promise<{ token: HostJoinToken | null; error: string | null }> {
  if (request.role === 'coding') {
    try {
      const authRoot = '/api/v1/studio/auth';
      const proof = authenticatorCode === null
        ? await getPasskey(await firstValueFrom(auth.passkeyStepUpOptions(authRoot))) : undefined;
      await firstValueFrom(auth.stepUp(authenticatorCode ?? undefined, proof, authRoot));
    } catch {
      return { token: null, error: 'Owner verification failed. Try a passkey or a new authenticator code.' };
    }
  }
  try {
    const token = await firstValueFrom(http.post<HostJoinToken>('/api/v1/management/host-join-tokens', request));
    return { token, error: null };
  } catch {
    return { token: null, error: 'The join token could not be issued. Check the host name and owner session.' };
  }
}
