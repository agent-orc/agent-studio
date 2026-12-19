import { GraphPreviewDirective } from '../../features/focus-graph/references/graph-preview/graph-preview';
import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { NgTemplateOutlet } from '@angular/common';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { dossierPatternIcon, dossierStatusLabel, dossierStatusTone } from '../../models/dossier-presentation';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { DossierReferenceNavigationService } from '../../services/dossier-reference-navigation.service';
import type { DossierReference } from '../../services/dossier-reference.util';

/**
 * The Dossier's chip, sibling of the task reference microcard (AGT-2812).
 *
 * One quiet line: pattern glyph, reference key, title, and the status when it
 * is known. The primary action is the Dossier view - never the raw file - and
 * the entry-point source stays available as the secondary action.
 */
@Component({
  selector: 'app-dossier-reference-chip',
  standalone: true,
  imports: [NgTemplateOutlet, AppTooltipDirective, GraphPreviewDirective, StudioIconComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './dossier-reference-chip.html',
  styleUrl: './dossier-reference-chip.scss',
})
export class DossierReferenceChipComponent {
  readonly reference = input.required<DossierReference>();
  /**
   * Rows that already navigate to the Dossier (search results) embed the chip
   * as presentation only; a link inside their button would be invalid markup.
   */
  readonly interactive = input(true);
  /** Drop the title where the host row already shows it (search results). */
  readonly compact = input(false);
  readonly testId = input('dossier-reference-chip');
  private readonly navigation = inject(DossierReferenceNavigationService);

  readonly label = computed(() => this.reference().key ?? this.reference().id);
  readonly icon = computed(() => dossierPatternIcon(this.reference().pattern));
  readonly statusLabel = computed(() => dossierStatusLabel(this.reference()));
  readonly statusTone = computed(() => dossierStatusTone(this.reference()));
  readonly route = computed(() => this.navigation.routeFor(this.reference()));
  readonly ariaLabel = computed(() =>
    `Open Dossier ${this.label()}: ${this.reference().title}`);
  readonly sourceLabel = computed(() => `Open source ${this.reference().entryPath}`);
  readonly preview = computed(() => ({
    project: this.reference().projectName,
    focus: `document:${this.reference().id}`,
    title: this.reference().title,
  }));

  open(event: MouseEvent): void {
    event.preventDefault();
    this.navigation.openDossier(this.reference());
  }

  openSource(event: MouseEvent): void {
    event.preventDefault();
    event.stopPropagation();
    this.navigation.openSource(this.reference());
  }
}
