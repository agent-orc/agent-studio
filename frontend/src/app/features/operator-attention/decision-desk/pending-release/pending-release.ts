import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal } from '@angular/core';
import { TechnicalDetailsComponent } from '../../../../components/technical-details/technical-details';
import { laneName } from '../../../../models/lane-presentation';
import { NowTickService } from '../../../../services/now-tick.service';
import { PublicDemoModeService } from '../../../../services/public-demo-mode.service';
import { TaskReferenceNavigationService } from '../../../../services/task-reference-navigation.service';
import { attentionAge, type OperatorAttentionItem, type PendingRelease } from '../../models/operator-attention.model';
import { OperatorAttentionService } from '../../services/operator-attention.service';
import { decisionError } from '../decision-action.service';

/**
 * AGT-5389: a finished card whose missing release holds back other cards, with
 * the release itself. The server decides who may release.
 */
@Component({
  selector: 'app-pending-release',
  imports: [AppTooltipDirective, TechnicalDetailsComponent],
  host: { 'data-testid': 'pending-release' },
  templateUrl: './pending-release.html',
  styleUrl: './pending-release.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class PendingReleaseComponent {
  private readonly attention = inject(OperatorAttentionService);
  private readonly references = inject(TaskReferenceNavigationService);
  private readonly demo = inject(PublicDemoModeService);
  private readonly now = inject(NowTickService).now;

  readonly item = input.required<OperatorAttentionItem>();
  readonly release = input.required<PendingRelease>();
  readonly released = output<void>();

  protected readonly laneName = laneName;
  protected readonly pending = signal(false);
  /** The failure belongs to its item, so another selection never shows it. */
  private readonly failure = signal<{ id: string; message: string } | null>(null);
  protected readonly error = computed(() => {
    const failure = this.failure();
    return failure?.id === this.item().id ? failure.message : null;
  });
  protected readonly hiddenCount = computed(() => this.release().waitingCount - this.release().waitingCards.length);
  protected readonly refusal = computed(() => this.demo.readOnly()
    ? 'This installation is read-only, so nothing can be released here.'
    : this.release().canRelease ? null
      : `You cannot release this card. It needs the right to approve production deployments in ${this.item().project}.`);

  protected age(at: string): string {
    return attentionAge(at, this.now());
  }

  protected openWaiting(key: string): void {
    this.references.openReferenceOrNotify(key);
  }

  protected openCard(): void {
    this.references.openCreatedTask(this.release().watchPath, this.release().jobId);
  }

  async confirm(): Promise<void> {
    if (this.pending() || this.refusal()) return;
    const item = this.item();
    this.pending.set(true);
    this.failure.set(null);
    try {
      await this.attention.release(item);
      this.released.emit();
    } catch (error) {
      this.failure.set({ id: item.id, message: decisionError(error, 'The card could not be released. Refresh and try again.') });
    } finally {
      this.pending.set(false);
    }
  }
}
