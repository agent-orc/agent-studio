import { HttpClient } from '@angular/common/http';
import { Injectable, OnDestroy, computed, inject, signal } from '@angular/core';
import { Observable, exhaustMap, filter, map, take, tap, timer, timeout } from 'rxjs';
import { NotificationService } from '@studio/ui/services/notification.service';
import {
  providerAuthBadgesForSnapshot,
  type ProviderAuthBadge,
  type DeviceLoginProvider,
  type DeviceLoginStartResponse,
  type DeviceLoginStatusResponse,
  type ClaudeSignInMode,
  type ClaudeSignInStartResponse,
  type ClaudeSignInStatusResponse,
  type ProviderAuthProvisioningRequest,
  type ProviderAuthProvisioningResponse,
} from '../models/provider-auth.model';
import type { RemoteRunnerLinkHealth, TaskServerRunnerCapabilitySnapshot } from '../models/remote-host.model';

@Injectable({ providedIn: 'root' })
export class ProviderAuthStatusService implements OnDestroy {
  private static readonly RefreshMs = 60_000;
  private readonly http = inject(HttpClient, { optional: true });
  private readonly notifications = inject(NotificationService);
  private readonly snapshots = signal<readonly TaskServerRunnerCapabilitySnapshot[]>([]);
  readonly capabilitySnapshots = this.snapshots.asReadonly();
  readonly links = signal<readonly RemoteRunnerLinkHealth[]>([]);
  private timer: ReturnType<typeof setInterval> | null = null;
  private previous = new Map<string, ProviderAuthBadge>();
  private expiryWarnings = new Set<string>();

  readonly loaded = signal(false);
  readonly statuses = computed(() => this.snapshots()
    .flatMap(snapshot => providerAuthBadgesForSnapshot(snapshot, Date.now())));

  start(): void {
    if (this.timer || !this.http) return;
    this.refresh();
    this.timer = setInterval(() => this.refresh(), ProviderAuthStatusService.RefreshMs);
  }

  stop(): void {
    if (this.timer) clearInterval(this.timer);
    this.timer = null;
  }

  ngOnDestroy(): void {
    this.stop();
  }

  refresh(): void {
    if (!this.http) return;
    this.http.get<TaskServerRunnerCapabilitySnapshot[]>('/api/v1/management/remote-hosts').subscribe({
      next: snapshots => {
        this.ingest(snapshots ?? []);
        this.refreshLinks();
      },
      error: () => undefined,
    });
  }

  private refreshLinks(): void {
    this.http?.get<RemoteRunnerLinkHealth[]>('/api/v1/management/links').subscribe({
      next: links => this.links.set(links ?? []),
      error: () => undefined,
    });
  }

  ingest(snapshots: readonly TaskServerRunnerCapabilitySnapshot[]): void {
    const wasLoaded = this.loaded();
    this.snapshots.set(snapshots);
    const next = new Map(this.statuses().map(status => [status.id, status]));
    if (wasLoaded) {
      for (const [id, current] of next) {
        const prior = this.previous.get(id);
        if (prior?.state === 'ok'
          && current.state === 'unavailable'
          && current.consecutiveFailures >= 2
          && (!current.signal || current.signal === 'signed-out')) {
          this.notifications.warning(
            `${current.providerLabel} authentication changed from OK to unavailable on ${current.hostName}. Ready cards assigned to this host are waiting. ${current.detail}`,
            `${current.providerLabel} sign-in required`,
          );
        }
      }
    }
    for (const current of next.values()) {
      if (!current.expiresSoon || !current.expiresAt || !current.expiryLabel) continue;
      const warningKey = `${current.id}:${current.expiresAt}`;
      if (this.expiryWarnings.has(warningKey)) continue;
      this.expiryWarnings.add(warningKey);
      this.notifications.warning(
        `${current.providerLabel} authentication on ${current.hostName} ${current.expiryLabel.toLowerCase()}. Renew it before Ready cards are held.`,
        `${current.providerLabel} authentication expires soon`,
      );
    }
    this.previous = next;
    this.loaded.set(true);
  }

  provision(request: ProviderAuthProvisioningRequest): Observable<ProviderAuthProvisioningResponse> {
    if (!this.http) throw new Error('Provider-auth provisioning requires the Studio HTTP client.');
    return this.http.post<ProviderAuthProvisioningResponse>(
      '/api/v1/management/remote-hosts/provider-auth',
      request,
    );
  }

  waitForRenewalCompletion(operationId: string, timeoutMs = 75_000, sshTarget?: string): Observable<'complete' | 'recovery-required'> {
    if (!this.http) throw new Error('Provider renewal verification requires the Studio HTTP client.');
    return timer(0, 2_000).pipe(
      exhaustMap(() => this.http!.get<{ step: string }>(
        `/api/v1/management/remote-hosts/provider-auth-renewals/${encodeURIComponent(operationId)}` +
        (sshTarget ? `?sshTarget=${encodeURIComponent(sshTarget)}` : ''))),
      map(receipt => receipt.step),
      filter((step): step is 'complete' | 'recovery-required' =>
        step === 'complete' || step === 'recovery-required'),
      take(1),
      timeout({ first: timeoutMs }),
    );
  }

  /**
   * The one device sign-in API: the first-run checklist and the Access and Execution Hosts actions call it.
   * The target runner pins the sign-in to the badge's service identity, because the coding and the review
   * runner of one host own separate CLI homes.
   */
  startDeviceLogin(
    hostId: string,
    provider: DeviceLoginProvider,
    targetRunnerId?: string | null,
    codexEntryId?: number,
  ): Observable<DeviceLoginStartResponse> {
    if (!this.http) throw new Error('Device sign-in requires the Studio HTTP client.');
    return this.http.post<DeviceLoginStartResponse>(
      '/api/v1/management/device-logins',
      { hostId, provider, targetRunnerId: targetRunnerId || null, ...(codexEntryId === undefined ? {} : { codexEntryId }) },
    );
  }

  deviceLoginStatus(handle: string, sessionKey: string): Observable<DeviceLoginStatusResponse> {
    if (!this.http) throw new Error('Device sign-in requires the Studio HTTP client.');
    return this.http.get<DeviceLoginStatusResponse>(
      `/api/v1/management/device-logins/${encodeURIComponent(handle)}`,
      { headers: { 'X-Device-Login-Session': sessionKey } },
    );
  }

  cancelDeviceLogin(handle: string, sessionKey: string): Observable<void> {
    if (!this.http) throw new Error('Device sign-in requires the Studio HTTP client.');
    return this.http.post<void>(
      `/api/v1/management/device-logins/${encodeURIComponent(handle)}/cancel`,
      {},
      { headers: { 'X-Device-Login-Session': sessionKey } },
    );
  }

  /**
   * Sends the authorization code the Owner pasted after the Claude browser sign-in. The Task Server
   * accepts one code per session and hands it once to the claiming runner; the reply never echoes it.
   */
  submitDeviceLoginCode(handle: string, sessionKey: string, code: string): Observable<void> {
    if (!this.http) throw new Error('Device sign-in requires the Studio HTTP client.');
    return this.http.post<void>(
      `/api/v1/management/device-logins/${encodeURIComponent(handle)}/code`,
      { code },
      { headers: { 'X-Device-Login-Session': sessionKey } },
    );
  }

  /** Cancels a queued or running session for a surface that is going away; nobody waits for the answer. */
  cancelActiveDeviceLogin(session: { handle: string; sessionKey: string; state: string } | null): void {
    if (!session || (session.state !== 'queued' && session.state !== 'running')) return;
    this.cancelDeviceLogin(session.handle, session.sessionKey).subscribe({ error: () => undefined });
  }

  startClaudeSignIn(
    hostId: string,
    sshTarget: string,
    mode: ClaudeSignInMode = 'environment',
  ): Observable<ClaudeSignInStartResponse> {
    if (!this.http) throw new Error('Claude sign-in requires the Studio HTTP client.');
    const idempotencyKey = `signin-${crypto.randomUUID()}`;
    return this.http.post<ClaudeSignInStartResponse>(
      `/api/v1/management/remote-hosts/${encodeURIComponent(hostId)}/claude-sign-in`,
      { sshTarget, idempotencyKey, mode },
    );
  }

  claudeSignInStatus(hostId: string, handle: string, sshTarget?: string): Observable<ClaudeSignInStatusResponse> {
    if (!this.http) throw new Error('Claude sign-in requires the Studio HTTP client.');
    // The target lets a restarted Studio finalize a pending host renewal.
    return this.http.get<ClaudeSignInStatusResponse>(
      `/api/v1/management/remote-hosts/${encodeURIComponent(hostId)}/claude-sign-in/${encodeURIComponent(handle)}` +
        (sshTarget ? `?sshTarget=${encodeURIComponent(sshTarget)}` : ''),
    );
  }

  cancelClaudeSignIn(hostId: string, handle: string): Observable<ClaudeSignInStatusResponse> {
    if (!this.http) throw new Error('Claude sign-in requires the Studio HTTP client.');
    return this.http.post<ClaudeSignInStatusResponse>(
      `/api/v1/management/remote-hosts/${encodeURIComponent(hostId)}/claude-sign-in/${encodeURIComponent(handle)}/cancel`,
      {},
    );
  }

  waitForFreshProbe(
    provider: string,
    aliases: readonly string[],
    baselineAdvertisedAt: string | null,
    timeoutMs = 75_000,
  ): Observable<ProviderAuthBadge> {
    if (!this.http) throw new Error('Provider-auth verification requires the Studio HTTP client.');
    const baseline = baselineAdvertisedAt ? Date.parse(baselineAdvertisedAt) : Number.NEGATIVE_INFINITY;
    const normalizedAliases = new Set(aliases.filter(Boolean).map(alias => alias.toLowerCase()));
    return timer(0, 2_000).pipe(
      exhaustMap(() => this.http!.get<TaskServerRunnerCapabilitySnapshot[]>('/api/v1/management/remote-hosts')),
      tap(snapshots => this.ingest(snapshots ?? [])),
      map(() => this.statuses().find(status =>
        status.provider === provider
        && status.state === 'ok'
        && status.aliases.some(alias => normalizedAliases.has(alias.toLowerCase()))
        && (status.advertisedAt ? Date.parse(status.advertisedAt) > baseline : false))),
      filter((status): status is ProviderAuthBadge => !!status),
      take(1),
      timeout({ first: timeoutMs }),
    );
  }
}
