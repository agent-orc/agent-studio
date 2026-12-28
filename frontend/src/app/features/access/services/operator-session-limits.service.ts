import { sendConfirmed, type StepUpRequestContent } from '../../../models/step-up.model';
import { stepUpMessage } from '../../../services/step-up-error';
import { HttpClient } from '@angular/common/http';
import { Injectable, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';

export interface OperatorSessionLimits {
  defaultLifetimeHours: number;
  ownerLifetimeHours: number | null;
  adminLifetimeHours: number | null;
  idleHours: number;
}
export const SESSION_LIFETIMES = [8, 24, 168, 720, 0] as const;
export function lifetimeLabel(hours: number | null | undefined): string {
  return hours === 0 || hours == null ? 'Until revoked' : hours === 168 ? '7 days' : hours === 720 ? '30 days' : `${hours} hours`;
}
const LIMITS = '/api/auth/iam/session-limits';

@Injectable({ providedIn: 'root' })
export class OperatorSessionLimitsService {
  private readonly http = inject(HttpClient);
  readonly limits = signal<OperatorSessionLimits | null>(null);
  readonly busy = signal(false);
  readonly error = signal<string | null>(null);

  async load(): Promise<void> {
    try { this.limits.set(await firstValueFrom(this.http.get<OperatorSessionLimits>(LIMITS))); }
    catch { this.error.set('Session limits could not be loaded.'); }
  }

  /** The installation limits, or with an agent id that agent's own lifetime limit. */
  request(limits: OperatorSessionLimits, agentId?: string, hours?: number | null): StepUpRequestContent {
    return agentId
      ? { method: 'PUT', url: `/api/auth/iam/operator-agents/${encodeURIComponent(agentId)}/lifetime-limit`, body: { lifetimeHours: hours } }
      : { method: 'PUT', url: LIMITS, body: limits };
  }

  async save(limits: OperatorSessionLimits, agentId?: string, hours?: number | null): Promise<boolean> {
    this.busy.set(true); this.error.set(null);
    try {
      await firstValueFrom(sendConfirmed(this.http, this.request(limits, agentId, hours)));
      await this.load();
      return true;
    } catch (error: unknown) {
      this.error.set(stepUpMessage(error, 'Session limits could not be saved.'));
      return false;
    } finally { this.busy.set(false); }
  }
}
