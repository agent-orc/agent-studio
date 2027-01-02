import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, effect, inject, input, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { Subscription } from 'rxjs';
import {
  decisionRecordUrl, versionContentUrl, versionKindLabel, versionLabel,
  type DecisionVersionComparison, type DecisionVersionContent,
} from '../decision-record';

interface OpenedVersion {
  key: string;
  content: DecisionVersionContent | null;
  error: boolean;
}

/**
 * AGT-4975: the versions that shaped a decision, as they were then and as they are today.
 * "Version then" opens kept content in place; model and platform show their identifier only.
 */
@Component({
  selector: 'app-decision-versions',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [AppTooltipDirective, LoadingSurfaceComponent, DisclosureMarkerComponent, StatusIndicatorComponent],
  templateUrl: './decision-versions.component.html',
  styleUrl: './decision-versions.component.scss',
})
export class DecisionVersionsComponent {
  private readonly http = inject(HttpClient);
  private readonly destroyRef = inject(DestroyRef);
  readonly recordId = input.required<string>();
  protected readonly rows = signal<DecisionVersionComparison[] | null>(null);
  protected readonly error = signal(false);
  protected readonly opened = signal<OpenedVersion | null>(null);
  protected readonly kindLabel = versionKindLabel;
  protected readonly label = versionLabel;
  private openRequest?: Subscription;

  constructor() {
    effect(onCleanup => {
      const url = decisionRecordUrl(this.recordId()) + '/versions';
      this.rows.set(null);
      this.error.set(false);
      this.close();
      const request = this.http.get<DecisionVersionComparison[]>(url).subscribe({
        next: rows => this.rows.set(rows),
        error: () => this.error.set(true),
      });
      onCleanup(() => request.unsubscribe());
    });
  }

  protected key(row: DecisionVersionComparison): string {
    return JSON.stringify([row.kind, row.id, row.then.version]);
  }

  protected contentUrl(row: DecisionVersionComparison): string { return versionContentUrl(row, row.then.version); }

  /** Opens the kept content of a version below its row; a second click closes it. */
  protected toggle(event: Event, row: DecisionVersionComparison): void {
    event.preventDefault();
    const key = this.key(row);
    const wasOpen = this.opened()?.key === key;
    this.close();
    if (wasOpen) return;
    this.opened.set({ key, content: null, error: false });
    this.openRequest = this.http.get<DecisionVersionContent>(this.contentUrl(row))
      .pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
        next: content => { if (this.opened()?.key === key) this.opened.set({ key, content, error: false }); },
        error: () => { if (this.opened()?.key === key) this.opened.set({ key, content: null, error: true }); },
      });
  }

  protected close(): void {
    this.openRequest?.unsubscribe();
    this.openRequest = undefined;
    this.opened.set(null);
  }
}
