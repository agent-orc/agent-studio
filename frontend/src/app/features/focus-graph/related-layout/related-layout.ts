import { GraphPreviewDirective } from '../references/graph-preview/graph-preview';
import { DatePipe, NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal } from '@angular/core';
import { CountBadgeComponent } from '@studio/ui/components/count-badge/count-badge.component';
import { catchError, forkJoin, map, of } from 'rxjs';
import type { GraphNeighbourhood, GraphNode } from '../focus-graph.model';
import { FocusGraphService, graphStateLabel } from '../focus-graph.service';
import { panelRelations, relatedGroups } from '../related-groups';

@Component({
  selector: 'app-related-layout',
  imports: [CountBadgeComponent, DatePipe, NgTemplateOutlet, GraphPreviewDirective],
  templateUrl: './related-layout.html',
  styleUrl: './related-layout.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RelatedLayoutComponent {
  readonly focus = input.required<string | null>();
  readonly project = input<string | null>(null);
  readonly projects = input<readonly string[]>([]);
  readonly revision = input<unknown>();
  readonly fill = input(false);
  readonly client = inject(FocusGraphService);
  private readonly neighbourhoods = signal<GraphNeighbourhood[]>([]);
  readonly page = computed(() => {
    const prefix = this.focus()?.split(':')[0];
    return prefix === 'planned' ? 'card' : prefix ?? '';
  });
  readonly hasScope = computed(() => !!this.focus() && (!!this.project() || this.projects().length > 0));
  readonly trail = computed(() => this.page() === 'team-member' ? [] : this.neighbourhoods()[0]?.lineage ?? []);
  readonly object = computed<GraphNode | undefined>(() => this.neighbourhoods()[0]?.nodes[0]);
  readonly sections = computed(() => this.neighbourhoods().map(graph => ({
    graph, groups: relatedGroups(this.page(), graph),
  })));
  readonly stateLabel = graphStateLabel;

  constructor() {
    effect(onCleanup => {
      const focus = this.focus();
      const project = this.project();
      const projects = project ? [project] : this.projects();
      const page = this.page();
      this.revision();
      this.neighbourhoods.set([]);
      if (!focus || !projects.length) return;
      const request = forkJoin(projects.map(name => this.client.read(name,
        { focus, depth: '1', relations: panelRelations(page) }, true).pipe(catchError(() => of(null)))))
        // A reply without nodes and edges (an unknown project, a stubbed route)
        // is no neighbourhood; it must not take the page down.
        .pipe(map(results => results.filter((result): result is GraphNeighbourhood =>
          Array.isArray(result?.nodes) && Array.isArray(result?.edges))))
        .subscribe(results => this.neighbourhoods.set(results));
      onCleanup(() => request.unsubscribe());
    });
  }

  graphTarget(graph: GraphNeighbourhood, relation?: string) {
    return { kind: 'graph' as const, projectName: graph.project,
      options: { focus: graph.focus ?? undefined, depth: '1', relations: relation } };
  }

}
