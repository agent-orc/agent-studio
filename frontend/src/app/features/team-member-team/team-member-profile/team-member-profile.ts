import { CurrencyPipe, DatePipe, DecimalPipe } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal } from '@angular/core';
import { VersionHistoryComponent } from '../../decision-records/version-history/version-history.component';

interface ReadSource {
  kind: string;
  ref: string;
  revision: string;
  tokenCount?: number | null;
}

export interface TeamMemberProfile {
  memberSinceUtc: string;
  runs: number;
  activeDays: number;
  notes: number;
  lessons: number;
  decisions: { count: number; accepted: number; overridden: number; acceptancePercent: number | null };
  weeks: { startUtc: string; notes: number; acceptancePercent: number | null; pricedUsd: number; unknownPriceSessions: number }[];
  models: { model: string; thinkingLevel: string | null; fromUtc: string; toUtc: string | null; decisions: number }[];
  /** The model of a member that never ran, as its route would choose it now. */
  plannedModel?: { model: string; thinkingLevel: string | null } | null;
  lastContext: { atUtc: string; sources: ReadSource[]; omitted: string[] | null } | null;
  costs: { lastSessionUsd: number | null; averageSessionUsd: number | null; thisWeekPricedUsd: number;
    thisWeekUnknownPriceSessions: number; thisWeekTokens: number; weeklyBudgetTokens: number };
  names: { name: string; handle: string | null; fromUtc: string; toUtc: string | null; actor: string }[];
}

@Component({
  selector: 'app-team-member-profile',
  templateUrl: './team-member-profile.html',
  styleUrl: './team-member-profile.scss',
  imports: [DatePipe, DecimalPipe, CurrencyPipe, VersionHistoryComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamMemberProfileComponent {
  private readonly http = inject(HttpClient);
  readonly endpoint = input.required<string>();
  readonly refresh = input<unknown>();
  readonly profile = signal<TeamMemberProfile | null>(null);
  readonly unavailable = signal(false);
  readonly retry = signal(0);
  /** AGT-4976: the instance whose settings history the profile shows, from `.../instances/{id}`. */
  readonly instanceId = computed(() => {
    const segment = this.endpoint().split('/instances/')[1]?.split('/')[0];
    return segment ? decodeURIComponent(segment) : null;
  });

  constructor() {
    effect(onCleanup => {
      const url = this.endpoint() + '/profile';
      this.refresh();
      this.retry();
      this.profile.set(null);
      this.unavailable.set(false);
      const request = this.http.get<TeamMemberProfile>(url).subscribe({
        next: value => this.profile.set(value),
        error: () => this.unavailable.set(true),
      });
      onCleanup(() => request.unsubscribe());
    });
  }

  retryLoad(): void { this.retry.update(value => value + 1); }

  sourceKey(source: ReadSource): string {
    return JSON.stringify([source.kind, source.ref, source.revision]);
  }
}
