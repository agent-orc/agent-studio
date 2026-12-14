import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, effect, inject, input, signal } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import {
  changeActorLabel, changeDiffLabel, changeEffectLabel, changeEffectTone, versionKindLabel, type DecisionChangeEntry,
} from '../../../decision-records/decision-record';

/** AGT-4976: the decision log filter "Changes": every change and team-change record, newest first. */
@Component({
  selector: 'app-change-decision-list',
  imports: [StatusIndicatorComponent],
  templateUrl: './change-decision-list.html',
  styleUrl: './change-decision-list.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ChangeDecisionListComponent {
  private readonly http = inject(HttpClient);
  /** A changing value (the desk's refresh) reloads the list. */
  readonly reload = input<unknown>(null);
  protected readonly entries = signal<readonly DecisionChangeEntry[] | null>(null);
  protected readonly failed = signal(false);
  protected readonly actor = changeActorLabel;
  protected readonly diff = changeDiffLabel;
  protected readonly kindLabel = versionKindLabel;
  protected readonly effectLabel = changeEffectLabel;
  protected readonly effectTone = changeEffectTone;

  constructor() {
    effect(onCleanup => {
      this.reload();
      this.failed.set(false);
      const request = this.http.get<DecisionChangeEntry[]>('/api/decision-records/changes').subscribe({
        next: entries => this.entries.set(Array.isArray(entries) ? entries : []),
        error: () => this.failed.set(true),
      });
      onCleanup(() => request.unsubscribe());
    });
  }

  protected date(entry: DecisionChangeEntry): string {
    return new Date(entry.atUtc).toISOString().slice(0, 16).replace('T', ' ') + ' UTC';
  }
}
