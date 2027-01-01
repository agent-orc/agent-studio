import { CurrencyPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { changeUserKind, costBasisLabel, type ChangePreview } from '../change-impact.model';

/**
 * AGT-4977: the consequences of a watched change as shown before saving, and as stored on
 * its change record. Fixed-limit violations come first because only they block saving.
 */
@Component({
  selector: 'app-change-consequences',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [CurrencyPipe, StatusIndicatorComponent],
  templateUrl: './change-consequences.component.html',
  styleUrl: './change-consequences.component.scss',
})
export class ChangeConsequencesComponent {
  readonly preview = input.required<ChangePreview>();
  readonly showEmpty = input(false);
  protected readonly userKind = changeUserKind;
  protected readonly basis = costBasisLabel;
  protected readonly delta = computed(() => {
    const cost = this.preview().weeklyCost;
    return cost ? cost.afterUsd - cost.beforeUsd : 0;
  });
  protected readonly waiting = computed(() => this.preview().openCards.filter(card => card.reason === 'waiting').length);
}
