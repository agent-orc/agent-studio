import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import {
  changeActorLabel, changeDiffLabel, changeEffectLabel, changeEffectTone, versionKindLabel, type DecisionChangeEntry,
} from '../../../decision-records/decision-record';

export type { DecisionChangeEntry };

/** AGT-4976: the decision log filter "Changes": every change and team-change record, newest first. */
@Component({
  selector: 'app-change-decision-list',
  imports: [StatusIndicatorComponent],
  templateUrl: './change-decision-list.html',
  styleUrl: './change-decision-list.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ChangeDecisionListComponent {
  readonly entries = input<readonly DecisionChangeEntry[] | null>(null);
  readonly failed = input(false);
  readonly retry = output<void>();
  protected readonly actor = changeActorLabel;
  protected readonly diff = changeDiffLabel;
  protected readonly kindLabel = versionKindLabel;
  protected readonly effectLabel = changeEffectLabel;
  protected readonly effectTone = changeEffectTone;

  protected date(entry: DecisionChangeEntry): string {
    return new Date(entry.atUtc).toISOString().slice(0, 16).replace('T', ' ') + ' UTC';
  }
}
