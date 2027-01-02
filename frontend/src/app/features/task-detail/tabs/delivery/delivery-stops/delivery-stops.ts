import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import type { CardDelivery } from '../../../../../models/card-delivery.model';
import { GitPaneService } from '../../../services/git-pane.service';
import { LayoutPanesService } from '../../../services/layout-panes.service';
import { MISSING, cardHref, fileCount, shortTime, stopRows } from '../delivery-view.model';

/** "Stops at the merge": when the delivery clashed with develop, in which files and with which cards. */
@Component({
  selector: 'app-delivery-stops',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DisclosureMarkerComponent],
  templateUrl: './delivery-stops.html',
  styleUrl: './delivery-stops.scss',
})
export class DeliveryStopsComponent {
  private readonly git = inject(GitPaneService);
  private readonly layout = inject(LayoutPanesService);
  readonly delivery = input.required<CardDelivery>();

  protected readonly rows = computed(() => stopRows(this.delivery()));
  /** Files the Code tab of this card can show. */
  private readonly shown = computed(() => new Set(this.delivery().document ? [] : this.git.commitFiles().map(file => file.path)));
  private readonly open = signal<ReadonlySet<string>>(new Set());

  protected readonly missing = MISSING;
  protected readonly time = shortTime;
  protected readonly fileCount = fileCount;
  protected readonly cardHref = cardHref;

  protected isOpen(at: string): boolean { return this.open().has(at); }

  protected toggle(at: string): void {
    this.open.update(open => {
      const next = new Set(open);
      if (!next.delete(at)) next.add(at);
      return next;
    });
  }

  protected hasCode(path: string): boolean { return this.shown().has(path); }

  protected openFile(path: string): void {
    // Selecting the selected file again would close its diff.
    if (this.git.selectedDiffPath() !== path) this.git.selectDiffPath(path);
    this.layout.openPane('code');
  }
}
