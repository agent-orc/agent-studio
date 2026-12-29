import { STEP_UP_ACTIONS, sendConfirmed, type StepUpAction, type StepUpRequestContent } from '../../../models/step-up.model';
import { needsStepUp, stepUpMessage } from '../../../services/step-up-error';
import { StepUpRequestsService } from '../../../services/step-up-requests.service';
import { HttpClient, HttpErrorResponse, HttpParams } from '@angular/common/http';
import { Injectable, inject, signal } from '@angular/core';
import { firstValueFrom, type Observable } from 'rxjs';
import type {
  AuditIntegrity,
  OneTimeOperatorSession,
  OperatorActivity,
  OperatorAgent,
  OperatorKillDrill,
  OperatorKillRecord,
  OperatorKillSwitchStatus,
  OperatorSession,
} from '../models/operator-agent.model';

const OPERATORS = '/api/auth/iam/operator-agents';
const KILL_SWITCH = '/api/auth/iam/operator-kill-switch';
const AUDIT = '/api/auth/audit';
/** Newest entries the activity view reads per request. */
export const OPERATOR_ACTIVITY_LIMIT = 200;

type LoadState = 'idle' | 'loading' | 'ready' | 'denied' | 'error';

/**
 * Owner-only operator agents and their audit trail. Every read and mutation is
 * refused for anyone but the Owner, so a refusal hides the operator sections
 * instead of showing an error.
 */
@Injectable({ providedIn: 'root' })
export class OperatorAgentsService {
  private readonly http = inject(HttpClient);
  private readonly stepUp = inject(StepUpRequestsService);
  private activityRequest = 0;
  private agentsRequest = 0;
  private agentsInFlight = 0;
  readonly agentFilter = signal<string | null>(null);
  readonly elevatedOnly = signal(false);
  /** Consumed by Access after its section and data have rendered. */
  readonly focusElevatedList = signal(false);

  readonly agents = signal<readonly OperatorAgent[]>([]);
  readonly state = signal<LoadState>('idle');
  /** True once the server has answered as for an Owner; a refusal or a missing route clears it. */
  readonly available = signal(false);
  readonly busy = signal(false);
  readonly error = signal<string | null>(null);

  readonly activity = signal<OperatorActivity | null>(null);
  readonly activityState = signal<LoadState>('idle');
  readonly activityError = signal<string | null>(null);
  /** The session the activity view is narrowed to; null shows every session. */
  readonly sessionFilter = signal<string | null>(null);
  readonly verifying = signal(false);

  readonly killSwitch = signal<OperatorKillSwitchStatus | null>(null);
  readonly killSwitchError = signal<string | null>(null);
  /** True while the switch or a drill runs; both are rare and must not be started twice. */
  readonly killing = signal(false);

  /** Header freshness preserves the shared loading and error state. */
  refresh(): Promise<void> {
    if (this.agentsInFlight || this.busy() || this.killing() || this.state() === 'denied') return Promise.resolve();
    return this.load(true);
  }

  async load(background = false): Promise<void> {
    const request = ++this.agentsRequest;
    this.agentsInFlight++;
    if (!background) {
      this.state.set('loading');
      this.error.set(null);
    }
    try {
      const agents = await firstValueFrom(this.http.get<OperatorAgent[]>(OPERATORS));
      if (request !== this.agentsRequest) return;
      this.agents.set(agents);
      this.available.set(true);
      this.state.set('ready');
    } catch (failure: unknown) {
      if (request !== this.agentsRequest || this.refused(failure) || background) return;
      this.state.set('error');
      this.error.set(stepUpMessage(failure, 'Operator agents could not be loaded.'));
    } finally {
      this.agentsInFlight--;
    }
  }

  async loadActivity(): Promise<void> {
    const request = ++this.activityRequest;
    const sessionId = this.sessionFilter();
    let params = new HttpParams().set('limit', OPERATOR_ACTIVITY_LIMIT);
    if (sessionId) params = params.set('sessionId', sessionId);
    if (this.agentFilter()) params = params.set('operatorAgentId', this.agentFilter()!);
    if (this.elevatedOnly()) params = params.set('elevatedOnly', true);
    this.activityState.set('loading');
    this.activityError.set(null);
    try {
      const activity = await firstValueFrom(this.http.get<OperatorActivity>(`${AUDIT}/operator-activity`, { params }));
      if (request !== this.activityRequest) return;
      this.activity.set(activity);
      this.activityState.set('ready');
    } catch (failure: unknown) {
      if (request !== this.activityRequest || this.refused(failure)) return;
      this.activityState.set('error');
      this.activityError.set(stepUpMessage(failure, 'Operator activity could not be loaded.'));
    }
  }

  filterSession(sessionId: string | null): Promise<void> {
    this.sessionFilter.set(sessionId);
    return this.loadActivity();
  }

  rearmRequest(agentId: string, sessionId: string, classId: string): StepUpRequestContent {
    return { method: 'POST', url: `${OPERATORS}/${encodeURIComponent(agentId)}/sessions/${encodeURIComponent(sessionId)}/rearm`, body: { classId } };
  }

  async rearm(agentId: string, sessionId: string, classId: string): Promise<boolean> {
    this.busy.set(true); this.error.set(null);
    try {
      await firstValueFrom(sendConfirmed(this.http, this.rearmRequest(agentId, sessionId, classId)));
      await this.load();
      return true;
    } catch (failure: unknown) {
      this.error.set(stepUpMessage(failure, 'The class could not be re-armed.'));
      return false;
    } finally { this.busy.set(false); }
  }

  /** Re-walks the hash chain on the server and shows the fresh result. */
  async verify(): Promise<AuditIntegrity | null> {
    this.verifying.set(true);
    this.activityError.set(null);
    try {
      const integrity = await firstValueFrom(this.http.post<AuditIntegrity>(`${AUDIT}/verify`, {}));
      const activity = this.activity();
      if (activity) this.activity.set({ ...activity, integrity });
      return integrity;
    } catch (failure: unknown) {
      if (!this.refused(failure, false)) this.activityError.set(stepUpMessage(failure, 'The audit chain could not be verified.'));
      return null;
    } finally {
      this.verifying.set(false);
    }
  }

  create(name: string, description: string): Promise<OperatorAgent | null> {
    return this.mutate(this.http.post<OperatorAgent>(OPERATORS, description ? { name, description } : { name }));
  }

  /** Disables the agent; the server revokes every session with it. */
  disable(agentId: string): Promise<unknown> {
    return this.mutate(this.http.delete(`${OPERATORS}/${encodeURIComponent(agentId)}`));
  }

  startSession(agentId: string, name: string, lifetimeHours: number): Promise<OneTimeOperatorSession | null> {
    return this.mutate(this.http.post<OneTimeOperatorSession>(
      `${OPERATORS}/${encodeURIComponent(agentId)}/sessions`, name ? { name, lifetimeHours } : { lifetimeHours }),
      [STEP_UP_ACTIONS.operatorSessionStart, `You confirm: start a session of ${this.agentName(agentId)} for ${hours(lifetimeHours)}.`]);
  }

  renewSession(agentId: string, sessionId: string, lifetimeHours: number): Promise<OperatorSession | null> {
    return this.mutate(this.http.post<OperatorSession>(
      `${OPERATORS}/${encodeURIComponent(agentId)}/sessions/${encodeURIComponent(sessionId)}/renew`, { lifetimeHours }),
      [STEP_UP_ACTIONS.operatorSessionRenew, `You confirm: renew a session of ${this.agentName(agentId)} for ${hours(lifetimeHours)}.`]);
  }

  /** Forgets a device: its sessions end, and a later sign-in with its key counts as an unknown device. */
  forgetDevice(agentId: string, deviceId: string): Promise<unknown> {
    return this.mutate(this.http.delete(`${OPERATORS}/${encodeURIComponent(agentId)}/devices/${encodeURIComponent(deviceId)}`));
  }

  async loadKillSwitch(): Promise<void> {
    try {
      this.killSwitch.set(await firstValueFrom(this.http.get<OperatorKillSwitchStatus>(KILL_SWITCH)));
      this.killSwitchError.set(null);
    } catch (failure: unknown) {
      if (!this.refused(failure)) this.killSwitchError.set(stepUpMessage(failure, 'The kill switch state could not be loaded.'));
    }
  }

  /** Ends every operator principal, session, and Operations Server principal at once. */
  endAllAccess(reason: string): Promise<OperatorKillRecord | null> {
    return this.kill(this.http.post<OperatorKillRecord>(`${KILL_SWITCH}/end-all`, reason ? { reason } : {}),
      'All operator access could not be ended.');
  }

  /** Ends one session; the agent and its other sessions keep working. */
  killSession(agentId: string, sessionId: string): Promise<OperatorKillRecord | null> {
    return this.kill(this.http.post<OperatorKillRecord>(
      `${OPERATORS}/${encodeURIComponent(agentId)}/sessions/${encodeURIComponent(sessionId)}/kill`, {}),
      'The session could not be ended.');
  }

  runDrill(): Promise<OperatorKillDrill | null> {
    return this.kill(this.http.post<OperatorKillDrill>(`${KILL_SWITCH}/drills`, {}), 'The drill could not be run.');
  }

  /** One kill switch call, then a reload of the agents, the switch state, and an open activity view. */
  private async kill<T>(request: Observable<T>, fallback: string): Promise<T | null> {
    this.killing.set(true);
    this.killSwitchError.set(null);
    try {
      const result = await firstValueFrom(request);
      await Promise.all([this.load(), this.loadKillSwitch(),
        this.activityState() === 'idle' ? Promise.resolve() : this.loadActivity()]);
      return result;
    } catch (failure: unknown) {
      if (!this.refused(failure, false)) this.killSwitchError.set(stepUpMessage(failure, fallback));
      return null;
    } finally {
      this.killing.set(false);
    }
  }

  private agentName(agentId: string): string {
    return this.agents().find(agent => agent.id === agentId)?.name ?? agentId;
  }

  /**
   * Runs one mutation, then reloads the agents and an already open activity
   * view. One that starts or extends a session names what the person confirms;
   * closing that dialog ends it without an error.
   */
  private async mutate<T>(request: Observable<T>, confirmation?: readonly [action: StepUpAction, sentence: string]): Promise<T | null> {
    this.busy.set(true);
    this.error.set(null);
    try {
      const sent = confirmation ? await this.stepUp.send(request, ...confirmation) : { value: await firstValueFrom(request) };
      if (!sent) return null;
      const result = sent.value;
      await Promise.all([this.load(), this.activityState() === 'idle' ? Promise.resolve() : this.loadActivity()]);
      return result;
    } catch (failure: unknown) {
      if (!this.refused(failure, false)) this.error.set(stepUpMessage(failure, 'The change could not be saved.'));
      return null;
    } finally {
      this.busy.set(false);
    }
  }

  /**
   * A refusal clears every cached value and hides the sections. A read that
   * finds no route means this server has no operator agents; a mutation that
   * finds no record is an ordinary error.
   */
  private refused(failure: unknown, missingHides = true): boolean {
    if (needsStepUp(failure)) return false;
    const status = failure instanceof HttpErrorResponse ? failure.status : 0;
    if (status !== 401 && status !== 403 && !(missingHides && status === 404)) return false;
    this.agentsRequest++;
    this.agents.set([]);
    this.activity.set(null);
    this.killSwitch.set(null);
    this.available.set(false);
    this.state.set('denied');
    this.activityState.set('denied');
    return true;
  }
}

function hours(count: number): string {
  return count === 1 ? '1 hour' : `${count} hours`;
}
