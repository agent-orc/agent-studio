import { ChangeDetectionStrategy, Component, computed, effect, inject, input, model, signal, untracked } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { RemoteHostDetailSummaryComponent } from '../remote-host-detail-summary/remote-host-detail-summary';
import {
  credentialAccountNoticeLabel,
  credentialDocHref,
  credentialDueLabel,
  credentialDueTone,
  credentialIndicatorTone,
  credentialEvidenceQualityLabel,
  credentialKindLabel,
  credentialLastVerifiedLabel,
  credentialHostAliases,
  credentialScopeLabel,
  credentialServiceLabel,
  credentialSourceLabel,
  credentialStatusPresentation,
  credentialSummary,
  type CredentialViewAction,
  type CredentialViewRow,
} from '../../models/credential-view.model';
import type { RemoteHost } from '../../models/remote-host.model';
import { providerAuthBadgesForHost } from '../../models/provider-auth.model';
import { ClaudeSignInDialogService } from '../../services/claude-sign-in-dialog.service';
import { CodexSignInDialogService } from '../../services/codex-sign-in-dialog.service';
import { CredentialViewService } from '../../services/credential-view.service';

/**
 * Credentials section of one execution host (I8, docs/credentials-and-logins/index.html#surface).
 * Shows kind, effective source, scope, owner, last verification and expiry or rotation
 * knowledge, with login health and service availability kept apart. Actions come from
 * the Task Server for the caller's role; renewal reuses the existing host sign-in flows.
 * Secret values have no reveal, download or copy affordance.
 */
@Component({
  // eslint-disable-next-line @angular-eslint/component-selector -- The host card owns the native section and its detail styling.
  selector: 'section[appHostCredentials]',
  standalone: true,
  imports: [DisclosureMarkerComponent, RemoteHostDetailSummaryComponent, StatusIndicatorComponent],
  templateUrl: './host-credentials.html',
  styleUrl: './host-credentials.scss',
  host: { 'data-testid': 'remote-host-detail-section-credentials' },
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class HostCredentialsComponent {
  readonly serviceTone = (availability: string | null): StatusTone => {
    switch (availability) {
      case 'available': return 'success';
      case 'limited': return 'warning';
      case 'unavailable': return 'danger';
      default: return 'neutral';
    }
  };
  private readonly claudeSignIn = inject(ClaudeSignInDialogService);
  private readonly codexSignIn = inject(CodexSignInDialogService);
  private readonly credentials = inject(CredentialViewService);
  readonly indicatorTone = credentialIndicatorTone;

  readonly host = input.required<RemoteHost>();
  readonly now = input(Date.now());

  /** The host card owns the disclosure, so a link can open this section like every other one. */
  readonly expanded = model(false);
  /** Opening the section reads the current credentials, whoever opened it. */
  private readonly loadOnOpen = effect(() => {
    if (this.expanded()) untracked(() => this.credentials.load());
  });
  readonly codexEntries = computed(() => (this.host().capabilityHealth ?? [])
    .filter(item => item.category === 'codex-sign-in' && item.isFresh)
    .map(item => {
      const signedIn = item.credentialHealth === 'valid'
        || (item.credentialHealth == null && (item.signal === 'ok' || item.signal === 'busy'));
      const inUse = item.signal === 'busy' || (item.placesInUse ?? 0) > 0;
      const count = item.placesInUse != null && item.placeLimit != null
        ? `${item.placesInUse} of ${item.placeLimit} in use` : null;
      const status = !signedIn ? 'Sign-in required' : inUse ? 'In use' : 'Signed in';
      return {
        id: Number(item.identity), signedIn, inUse, count,
        label: count ?? status, showWarning: count != null && !signedIn,
      };
    })
    .sort((left, right) => left.id - right.id));
  readonly codexSummary = computed(() => {
    const entries = this.codexEntries();
    const signedIn = entries.filter(entry => entry.signedIn).length;
    const summary = `Codex: ${signedIn} of ${entries.length} signed in`;
    if (entries.some(entry => entry.count != null)) return summary;
    return `${summary}, ${entries.filter(entry => entry.inUse).length} in use`;
  });
  readonly canSignIn = computed(() => this.credentials.view()?.role === 'owner');

  readonly unavailable = computed(() => this.credentials.state() === 'unavailable');
  private readonly hostAliases = computed(() => credentialHostAliases(this.host()));
  readonly rows = computed(() => this.credentials.view()?.rows
    .filter(row => this.hostAliases().has(row.hostId.toLowerCase())) ?? []);
  readonly accountNotices = computed(() => this.credentials.view()?.accountNotices
    ?.filter(notice => this.hostAliases().has(notice.hostId.toLowerCase()))
    .map(notice => ({ ...notice, label: credentialAccountNoticeLabel(notice) })) ?? []);
  readonly summary = computed(() => {
    const entries = this.codexEntries().length;
    if (entries && !this.rows().length && this.credentials.state() === 'ready') {
      return this.codexSummary();
    }
    return credentialSummary(this.rows(), this.credentials.state());
  });
  private readonly openRows = signal<ReadonlySet<string>>(new Set());
  readonly presented = computed(() => this.rows().map(row => ({
    row,
    kind: credentialKindLabel(row.kind),
    source: credentialSourceLabel(row),
    scope: credentialScopeLabel(row),
    lastVerified: credentialLastVerifiedLabel(row),
    due: credentialDueLabel(row.due, this.now()),
    dueTone: credentialDueTone(row.due),
    status: credentialStatusPresentation(row),
    service: credentialServiceLabel(row.serviceAvailability),
    quality: credentialEvidenceQualityLabel(row.evidenceQuality),
    runbook: credentialDocHref(row.runbookHref),
    detailId: `host-credential-detail-${row.credentialId.replace(/[^a-zA-Z0-9_-]/g, '-')}`,
  })));

  constructor() {
    this.credentials.ensureLoaded();
  }

  toggleSection(): void {
    this.expanded.update(open => !open);
  }

  isOpen(row: CredentialViewRow): boolean {
    return this.openRows().has(row.credentialId);
  }

  toggle(row: CredentialViewRow): void {
    this.openRows.update(open => {
      const next = new Set(open);
      if (!next.delete(row.credentialId)) next.add(row.credentialId);
      return next;
    });
  }

  actionHref(action: CredentialViewAction): string | null {
    return credentialDocHref(action.href);
  }

  renew(row: CredentialViewRow, action: CredentialViewAction): void {
    const host = this.host();
    const baseline = providerAuthBadgesForHost(host, this.now())
      .find(badge => badge.provider === row.provider)?.advertisedAt ?? null;
    const target = {
      hostId: row.hostId,
      runnerId: host.clientId || host.id,
      hostName: host.name,
      aliases: [host.id, host.clientId, host.capacityHostId ?? '', host.name].filter(Boolean),
      sshTarget: host.address,
      baselineAdvertisedAt: baseline,
    };
    if (action.method === 'R3') this.codexSignIn.open(target);
    else if (action.method === 'R2') this.claudeSignIn.open({ ...target, mode: 'native' });
    else if (action.method === 'R1') this.claudeSignIn.open({ ...target, mode: 'environment' });
  }

  signInEntry(entryId: number): void {
    const host = this.host();
    const badge = providerAuthBadgesForHost(host, this.now()).find(item => item.provider === 'codex');
    this.codexSignIn.open({ hostId: badge?.hostId || host.capacityHostId || host.id, runnerId: host.clientId || host.id,
      hostName: host.name, aliases: [host.id, host.clientId, host.name], sshTarget: host.address,
      baselineAdvertisedAt: badge?.advertisedAt ?? null, codexEntryId: entryId });
  }

  formatTime(value: string | null): string {
    return value
      ? new Date(value).toLocaleString('en-US', { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', hour12: false })
      : 'not recorded';
  }
}
