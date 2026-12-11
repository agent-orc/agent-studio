import { ChangeDetectionStrategy, Component, ViewEncapsulation, computed, inject, input } from '@angular/core';
import type { GraphNode } from '../../focus-graph.model';
import { FocusGraphService } from '../../focus-graph.service';
import { GraphPreviewDirective } from '../graph-preview/graph-preview';
import type { GraphReference } from '../graph-reference';

@Component({
  selector: 'app-graph-mention-chip',
  imports: [GraphPreviewDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  encapsulation: ViewEncapsulation.ShadowDom,
  templateUrl: './graph-mention-chip.html',
  styleUrl: './graph-mention-chip.scss',
})
export class GraphMentionChipComponent {
  readonly reference = input.required<GraphReference>();
  readonly node = input<GraphNode>();
  private readonly client = inject(FocusGraphService);
  readonly href = computed(() => {
    const { project, focus } = this.reference();
    const node = this.node();
    const tab = node && this.client.target(project, node);
    return (tab && this.client.href(tab, node)) || this.client.mentionHref(project, focus);
  });

  open(event: MouseEvent): void {
    event.stopPropagation();
    if (event.ctrlKey || event.metaKey || event.shiftKey || event.altKey || event.button !== 0) return;
    event.preventDefault();
    const { project, focus } = this.reference();
    const node = this.node();
    if (node) {
      this.openObject(project, focus, node);
      return;
    }
    this.client.preview(project, focus).subscribe(graph => {
      this.openObject(graph?.project ?? project, focus, graph?.nodes.find(item => item.id === graph.focus));
    });
  }

  private openObject(project: string, focus: string, node?: GraphNode): void {
    const tab = node && this.client.target(project, node);
    this.client.open(tab || { kind: 'graph', projectName: project, options: { focus } });
  }
}
