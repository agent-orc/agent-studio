import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal } from '@angular/core';
import { laneName } from '../../../../models/lane-presentation';
import { DossierReferenceChipComponent } from '../../../../components/dossier-reference-chip/dossier-reference-chip';
import { FocusGraphService } from '../../../focus-graph/focus-graph.service';
import type { GraphNeighbourhood } from '../../../focus-graph/focus-graph.model';
import { referenceMetadata } from '../../../focus-graph/references/graph-reference';
import type { BoardDocumentFocusDirective } from '../board-document-focus';

@Component({
  selector: 'app-board-document-summary',
  imports: [DossierReferenceChipComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './board-document-summary.html',
  styleUrl: './board-document-summary.scss',
})
export class BoardDocumentSummaryComponent {
  readonly focus = input.required<BoardDocumentFocusDirective>();
  readonly lanes = input.required<readonly string[]>();
  private readonly client = inject(FocusGraphService);
  private readonly graph = signal<GraphNeighbourhood | null>(null);
  readonly metadata = computed(() => {
    const graph = this.graph();
    return graph ? referenceMetadata(graph) : null;
  });
  readonly counts = computed(() => {
    const { total, lanes } = this.focus().counts();
    const states = new Set([...this.lanes(), ...lanes.keys()]);
    return { total, text: [...states].map(state => `${lanes.get(state) ?? 0} ${laneName(state)}`).join(', ') };
  });

  constructor() {
    effect(onCleanup => {
      const reference = this.focus().reference();
      this.graph.set(null);
      if (!reference) return;
      const request = this.client.preview(reference.projectName, `document:${reference.id}`)
        .subscribe(graph => this.graph.set(graph));
      onCleanup(() => request.unsubscribe());
    });
  }
}
