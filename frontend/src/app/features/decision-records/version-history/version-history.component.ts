import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, effect, inject, input, signal } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import {
  changeActorLabel, changeDiffLabel, changeEffectLabel, changeEffectTone, versionHistoryUrl, versionLabel,
  type VersionHistory, type VersionHistoryEntry,
} from '../decision-record';

/**
 * AGT-4976: the version history of one watched object, newest first, with the change
 * record of each version: actor, reason and a short diff. Hires and retirements of a
 * team member appear as their own rows.
 */
@Component({
  selector: 'app-version-history',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [AppTooltipDirective, LoadingSurfaceComponent, StatusIndicatorComponent],
  templateUrl: './version-history.component.html',
  styleUrl: './version-history.component.scss',
})
export class VersionHistoryComponent {
  private readonly http = inject(HttpClient);
  readonly kind = input.required<string>();
  readonly objectId = input.required<string>();
  readonly heading = input('Version history');
  /** A changing value (for example the saved settings) reloads the history. */
  readonly refresh = input<unknown>(null);
  protected readonly history = signal<VersionHistory | null>(null);
  protected readonly error = signal(false);
  protected readonly actor = changeActorLabel;
  protected readonly diff = changeDiffLabel;
  protected readonly effectLabel = changeEffectLabel;
  protected readonly effectTone = changeEffectTone;
  protected readonly headingId = `version-history-${nextId++}`;

  constructor() {
    effect(onCleanup => {
      this.refresh();
      const url = versionHistoryUrl(this.kind(), this.objectId());
      this.error.set(false);
      const request = this.http.get<VersionHistory>(url).subscribe({
        next: history => this.history.set({ ...history, entries: Array.isArray(history?.entries) ? history.entries : [] }),
        error: () => { this.history.set(null); this.error.set(true); },
      });
      onCleanup(() => request.unsubscribe());
    });
  }

  protected key(entry: VersionHistoryEntry): string {
    return JSON.stringify([entry.version, entry.change?.decisionId ?? null]);
  }

  /** A version made current again by a revert also has an older row; only the newest is current. */
  protected isCurrent(history: VersionHistory, entry: VersionHistoryEntry): boolean {
    return entry.version !== null && entry === history.entries.find(row => row.version === history.current);
  }

  protected label(entry: VersionHistoryEntry): string {
    if (entry.version === null) return entry.change?.kind === 'team-change' ? 'Team change' : 'Change';
    return versionLabel({ version: entry.version, number: entry.number, atUtc: entry.atUtc });
  }

  protected date(entry: VersionHistoryEntry): string {
    const value = entry.change?.atUtc ?? entry.atUtc;
    return value ? new Date(value).toISOString().slice(0, 16).replace('T', ' ') + ' UTC' : '';
  }
}

let nextId = 0;
