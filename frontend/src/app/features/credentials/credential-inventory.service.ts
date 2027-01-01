import { HttpClient } from '@angular/common/http';
import { DestroyRef, Injectable, effect, inject, signal, untracked } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { firstValueFrom, takeUntil, timer } from 'rxjs';
import type { GitHubOperationManifest } from './github-operation-manifest';
import { AuthSessionState } from '../../services/auth.service';
import type { RunnerCredentialRenewal } from '../../models/runner-credential-renewal';

export interface CredentialInventoryItem {
  id: string;
  category: 'provider' | 'repository' | 'service' | 'human';
  hostId: string;
  kind: string;
  label: string;
  scopes: readonly string[];
  repository: string | null;
  permission: string | null;
  expiresAt: string | null;
  lastUseAt: string | null;
  state: 'ok' | 'expiring' | 'missing' | 'unused' | 'unexpected' | 'unconfirmed';
  required: boolean;
  detail: string;
  affectedCards: readonly string[];
  issuer?: string | null;
  binding?: string | null;
  storageMode?: string | null;
  revocationReceipt?: string | null;
  lifetimeClass?: 'short-lived' | 'long-lived';
  holder?: string | null;
  target?: string | null;
  createdAt?: string | null;
  expiry?: string;
  rotationIntervalDays?: number | null;
  rotationDueAt?: string | null;
  rotationPlanSource?: string;
  renewal?: RunnerCredentialRenewal | null;
  rootKey?: {
    id: string;
    source: string;
    fingerprint: string | null;
    generationAt: string | null;
    escrowConfirmedAt: string | null;
  } | null;
}

export function credentialNeedsAttention(item: CredentialInventoryItem): boolean {
  return ['expiring', 'missing', 'unexpected', 'unconfirmed'].includes(item.state);
}

export interface CredentialInventory {
  generatedAt: string;
  items: readonly CredentialInventoryItem[];
  gitHubOperations?: GitHubOperationManifest | null;
}

@Injectable({ providedIn: 'root' })
export class CredentialInventoryService {
  private readonly http = inject(HttpClient, { optional: true });
  private readonly destroyRef = inject(DestroyRef);
  private readonly auth = inject(AuthSessionState);
  readonly inventory = signal<CredentialInventory | null>(null);
  readonly state = signal<'idle' | 'loading' | 'ready' | 'unavailable' | 'unsupported'>('idle');
  private polling = false;
  private waitingForProfile = false;
  private refreshQueued = false;

  constructor() {
    this.auth.signedOut.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(() => {
      this.polling = false;
      this.waitingForProfile = false;
      this.refreshQueued = false;
      this.inventory.set(null);
      this.state.set('idle');
    });
    effect(() => {
      if (this.auth.status()?.profile && this.waitingForProfile) {
        this.waitingForProfile = false;
        untracked(() => this.load());
      }
    });
  }

  ensureLoaded(): void {
    if (this.state() === 'idle') this.load();
  }

  load(): void {
    // The public demo has no owner and nothing to list; every other profile answers this route.
    const profile = this.auth.status()?.profile;
    if (!profile) {
      this.waitingForProfile = true;
      return;
    }
    if (profile !== 'networked' && profile !== 'local') {
      this.inventory.set(null);
      this.state.set('unsupported');
      return;
    }
    if (!this.polling) {
      this.polling = true;
      timer(60_000, 60_000).pipe(takeUntil(this.auth.signedOut), takeUntilDestroyed(this.destroyRef))
        .subscribe(() => this.load());
    }
    this.refresh();
  }

  async confirmEscrow(id: string, fingerprint: string): Promise<void> {
    if (!this.http) throw new Error('Credential inventory is unavailable.');
    await firstValueFrom(this.http.put<void>(
      `/api/v1/management/credential-inventory/root-keys/${encodeURIComponent(id)}/escrow`, { fingerprint })
      .pipe(takeUntil(this.auth.signedOut)));
    if (this.state() === 'loading') this.refreshQueued = true;
    else this.refresh();
  }

  private refresh(): void {
    if (this.state() === 'loading') return;
    if (!this.http) {
      this.state.set('unavailable');
      return;
    }
    this.state.set('loading');
    this.http.get<CredentialInventory>('/api/v1/management/credential-inventory')
      .pipe(takeUntil(this.auth.signedOut), takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: inventory => {
          this.inventory.set(inventory);
          this.state.set('ready');
          this.flushQueuedRefresh();
        },
        error: () => {
          this.inventory.set(null);
          this.state.set('unavailable');
          this.flushQueuedRefresh();
        },
      });
  }

  private flushQueuedRefresh(): void {
    if (!this.refreshQueued) return;
    this.refreshQueued = false;
    this.refresh();
  }
}
