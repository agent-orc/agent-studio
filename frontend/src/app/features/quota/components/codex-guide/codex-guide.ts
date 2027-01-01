import { DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, inject, signal } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { SegmentedControlComponent } from '@studio/ui';
import { catchError, map, of } from 'rxjs';
import { QUOTA_RESET_HEADLINE, quotaWaitHeadline, runnerWaitHeadline, SIGN_IN_WAIT_HEADLINE } from '../../../../models/ready-wait-reason';
import { capacity, limitOptions, totals, weeklyEstimate } from '../../models/codex-runs';
import { CodexCapacity } from '../../services/codex-capacity';
import { QuotaApiService } from '../../services/quota-api.service';
import { CodexWalkthroughComponent } from '../codex-walkthrough/codex-walkthrough';

@Component({
  selector: 'app-codex-guide',
  providers: [CodexCapacity],
  imports: [SegmentedControlComponent, CodexWalkthroughComponent, DecimalPipe],
  templateUrl: './codex-guide.html',
  styleUrl: './codex-guide.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class CodexGuideComponent {
  readonly settings = toSignal(inject(CodexCapacity).read().pipe(catchError(() => of(null))));
  private readonly weekly = toSignal(inject(QuotaApiService).getQuotaHistory('codex').pipe(
    map(history => history.windows.find(window => window.kind === 'weekly')?.forecast),
    catchError(() => of(undefined)),
  ));
  readonly options = computed(() => {
    const current = this.settings();
    return current ? limitOptions(current) : [];
  });
  readonly limit = signal<number | null>(null);
  readonly slots = signal(new Map<string, number>());
  readonly hosts = computed(() => {
    const current = this.settings();
    if (!current) return [];
    return current.hosts.length ? current.hosts : [{
      hostname: 'example', displayName: 'Maple', validSignIns: 1, hostSlotsInForce: 5, placesInUse: null,
    }];
  });
  readonly rows = computed(() => this.hosts().map(host => {
    const slots = this.slots().get(host.hostname) ?? host.hostSlotsInForce;
    const limit = this.limit() ?? this.settings()!.recommended;
    const row = capacity(host.validSignIns, limit, slots);
    const reason = row.places == null ? (slots == null ? null : 'Sign-in count missing')
      : slots == null ? 'Host slots missing'
      : row.places === slots ? 'Both limits are the same'
      : row.places < slots ? 'The sign-in is the limit' : 'The host is the limit';
    return { ...row, host, reason };
  }));
  readonly total = computed(() => totals(this.rows()));
  readonly estimate = computed(() => {
    const hosts = this.hosts();
    if (this.total().missing || hosts.some(host => host.placesInUse == null)) return null;
    const busy = hosts.reduce((sum, host) => sum + (host.placesInUse ?? 0), 0);
    return weeklyEstimate(this.weekly(), busy, this.total().runs);
  });
  readonly reasons = [
    [SIGN_IN_WAIT_HEADLINE, 'Check that Codex is signed in on a connected host. Wait for a place or raise the limit if the host has room.'],
    [runnerWaitHeadline('slots-full'), 'Wait for a card to finish or add coding slots if memory and cores allow.'],
    [runnerWaitHeadline('load-throttle'), 'Let the host load fall before starting more cards.'],
    [runnerWaitHeadline('provider-limit'), 'Check the provider limit and wait for capacity to return.'],
    [runnerWaitHeadline('quota-defer'), 'Check the usage cap and when the window resets.'],
    [quotaWaitHeadline('Waiting for Codex quota (Weekly)'), 'Wait for the named window to reset or choose another available provider.'],
    [QUOTA_RESET_HEADLINE, 'The card shows a time and the minutes left. The runner refreshes the reading and tries again after the reset.'],
    [quotaWaitHeadline('Waiting for Codex quota (Session)'), 'Wait for the session to reset. More places cannot extend this window.'],
    [quotaWaitHeadline(null), 'Check the provider readings and the time of the next reset.'],
  ];

  changeSlots(hostname: string, value: number) {
    this.slots.update(slots => new Map(slots).set(hostname, value));
  }

  marks(count: number) {
    return Array.from({ length: Math.min(count, 36) }, (_, index) => index);
  }
}
