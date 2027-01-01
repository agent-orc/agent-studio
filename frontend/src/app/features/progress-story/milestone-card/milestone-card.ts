import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import {
  categoryLabel, decidedByLabel, decisionHref, milestoneTime, statePresentation, usageLabel, type Milestone,
} from '../models/milestone';
import { MilestoneDigestStore } from '../state/milestone-digest.store';
import { MilestoneCodeChangeComponent } from '../milestone-code-change/milestone-code-change';
import { MilestoneUiChangeComponent } from '../milestone-ui-change/milestone-ui-change';

/**
 * One milestone of Progress & Story (AGT-5026): date, category, state, who
 * decided and the second opinion, name, story and pitch, the linked decision
 * records, before and after, the UI and code numbers, the usage chip, and the
 * owner actions seen and course correction. Neither action changes the
 * milestone state or blocks the team.
 */
@Component({
  selector: 'app-milestone-card',
  imports: [DisclosureMarkerComponent, MilestoneCodeChangeComponent, MilestoneUiChangeComponent, StatusIndicatorComponent],
  templateUrl: './milestone-card.html',
  styleUrl: './milestone-card.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class MilestoneCardComponent {
  readonly milestone = input.required<Milestone>();
  /** The workspace-wide digest names the project of each milestone (AGT-5116). */
  readonly showProject = input(false);

  private readonly store = inject(MilestoneDigestStore);
  protected readonly unread = computed(() => this.store.isUnread(this.milestone().id));
  protected readonly pending = computed(() => this.store.pending().has(this.milestone().id));
  protected readonly actionError = computed(() => this.store.actionErrors()[this.milestone().id] ?? null);

  protected readonly correctionOpen = signal(false);
  protected readonly correctionText = signal('');

  protected readonly state = computed(() => statePresentation(this.milestone().state));
  protected readonly category = computed(() => categoryLabel(this.milestone().category));
  protected readonly decidedBy = computed(() => decidedByLabel(this.milestone()));
  protected readonly usage = computed(() => usageLabel(this.milestone().usage));
  protected readonly time = milestoneTime;
  protected readonly decisionHref = decisionHref;

  protected readonly correctionFieldId = computed(() => `milestone-correction-${this.milestone().id}`);

  protected markSeen(): void {
    void this.store.markSeen(this.milestone().id);
  }

  protected toggleCorrection(): void {
    this.correctionOpen.update(open => !open);
  }

  protected async sendCorrection(event: Event): Promise<void> {
    event.preventDefault();
    const text = this.correctionText().trim();
    if (!text) return;
    if (await this.store.correctCourse(this.milestone().id, text)) {
      this.correctionText.set('');
      this.correctionOpen.set(false);
    }
  }

  protected correctionTone(state: string): 'info' | 'success' | 'neutral' {
    return state === 'open' ? 'info' : state === 'answered' ? 'success' : 'neutral';
  }

  protected correctionLabel(state: string): string {
    return state === 'open' ? 'Open' : state === 'answered' ? 'Answered' : state;
  }
}
