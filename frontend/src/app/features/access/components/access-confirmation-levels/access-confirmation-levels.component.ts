import { ChangeDetectionStrategy, Component, OnInit, computed, inject, signal } from '@angular/core';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import { OwnerStepUpComponent } from '../../../../components/owner-step-up/owner-step-up';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../../../models/step-up.model';
import { formatAccessTime } from '../../models/access.model';
import {
  CONFIRMATION_LEVELS,
  LEVEL_MEANINGS,
  fixedReason,
  groupConfirmationLevels,
  operationExplanation,
  operationLabel,
  optionReason,
  pendingLevelChanges,
  recentLevelChanges,
  type OperatorConfirmationLevelView,
} from '../../models/confirmation-level.model';
import { confirmationLevelLabel, type OperatorConfirmationLevel } from '../../models/operator-approval.model';
import { AccessService } from '../../services/access.service';
import { ConfirmationLevelsService } from '../../services/confirmation-levels.service';

/**
 * Settings > Access > Confirmation levels (AGT-4748): every level-gated
 * operation of the catalogue in its group, with a three-way switch. Changes
 * stay a draft until the Owner saves them; a save asks for one second factor
 * for all its changes, then sends them in one request.
 */
@Component({
  selector: 'app-access-confirmation-levels',
  standalone: true,
  imports: [OwnerStepUpComponent, SegmentedControlComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './access-confirmation-levels.component.html',
  styleUrl: './access-confirmation-levels.component.scss',
})
export class AccessConfirmationLevelsComponent implements OnInit {
  readonly service = inject(ConfirmationLevelsService);
  private readonly access = inject(AccessService);

  readonly time = formatAccessTime;
  readonly levelText = confirmationLevelLabel;
  readonly label = operationLabel;
  readonly explanation = operationExplanation;
  readonly fixed = fixedReason;
  readonly meanings = LEVEL_MEANINGS;
  readonly levels = CONFIRMATION_LEVELS;

  readonly draft = signal<Readonly<Record<string, OperatorConfirmationLevel>>>({});
  readonly note = signal('');
  /** The Owner asked to save; the second factor is asked inline until it is verified or the save is cancelled. */
  readonly confirming = signal(false);
  readonly savedCount = signal(0);

  readonly groups = computed(() => groupConfirmationLevels(this.service.levels()));
  readonly changes = computed(() => pendingLevelChanges(this.service.levels(), this.draft()));
  readonly purpose = computed<StepUpTarget | null>(() => {
    const changes = this.changes();
    if (!changes.length) return null;
    const labels = new Map(this.service.levels().map(view => [view.operation, operationLabel(view)]));
    const list = changes.map(change => `${labels.get(change.operation) ?? change.operation} to ${confirmationLevelLabel(change.level)}`).join(', ');
    return { ...this.service.request(changes, this.note().trim()), action: STEP_UP_ACTIONS.confirmationLevelChange, sentence: `You confirm: set ${list}.` };
  });
  readonly recent = computed(() => recentLevelChanges(this.service.levels()));

  ngOnInit(): void {
    if (this.service.state() === 'idle') void this.service.load();
  }

  current(view: OperatorConfirmationLevelView): OperatorConfirmationLevel {
    return this.draft()[view.operation] ?? view.level;
  }

  changed(view: OperatorConfirmationLevelView): boolean {
    return this.current(view) !== view.level;
  }

  options(view: OperatorConfirmationLevelView): SegmentedOption<OperatorConfirmationLevel>[] {
    return CONFIRMATION_LEVELS.map(level => {
      const reason = optionReason(view, level);
      return {
        value: level,
        label: confirmationLevelLabel(level),
        testid: `access-level-${view.operation}-${level}`,
        disabled: reason !== null,
        tooltip: reason ?? LEVEL_MEANINGS[level],
      };
    });
  }

  /** The visible reason for options this row cannot take; the fixed reason covers the whole switch. */
  floorReason(view: OperatorConfirmationLevelView): string | null {
    if (fixedReason(view)) return null;
    return CONFIRMATION_LEVELS.map(level => optionReason(view, level)).find(reason => reason !== null) ?? null;
  }

  choose(view: OperatorConfirmationLevelView, level: OperatorConfirmationLevel): void {
    if (optionReason(view, level) || this.service.saving()) return;
    this.draft.update(current => {
      const next = { ...current };
      if (level === view.level) delete next[view.operation];
      else next[view.operation] = level;
      return next;
    });
    this.savedCount.set(0);
    if (this.changes().length === 0) this.confirming.set(false);
  }

  discard(): void {
    this.draft.set({});
    this.note.set('');
    this.confirming.set(false);
    this.service.saveError.set(null);
  }

  /** A user id as its display name; unknown values stay as they are. */
  person(value: string | null): string {
    if (!value) return 'Unknown';
    const user = this.access.overview()?.users.find(candidate => candidate.id === value || candidate.username === value);
    return user?.displayName ?? value;
  }

  /** Runs after the inline second factor is verified: one request saves every change. */
  async save(): Promise<void> {
    const changes = this.changes();
    if (!changes.length) return;
    if (await this.service.save(changes, this.note().trim())) {
      this.savedCount.set(changes.length);
      this.draft.set({});
      this.note.set('');
      this.confirming.set(false);
    }
  }
}
