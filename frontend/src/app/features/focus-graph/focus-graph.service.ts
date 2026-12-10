import { HttpClient } from '@angular/common/http';
import { inject, Injectable } from '@angular/core';
import { laneName } from '../../models/lane-presentation';
import { ProjectLookupService } from '../../services/project-lookup.service';
import { studioRouteForTab } from '../studio-shell/services/studio-route';
import { StudioTabStateService } from '../studio-shell/services/studio-tab-state.service';
import type { StudioTab } from '../studio-shell/studio-shell.types';
import { graphQuery, type GraphNeighbourhood, type GraphNode, type GraphOptions } from './focus-graph.model';

@Injectable({ providedIn: 'root' })
export class FocusGraphService {
  private readonly http = inject(HttpClient);
  private readonly lookup = inject(ProjectLookupService);
  private readonly tabs = inject(StudioTabStateService);

  read(project: string, options: GraphOptions, lineage = false) {
    const params = graphQuery(options);
    if (lineage) params.set('lineage', 'true');
    return this.http.get<GraphNeighbourhood>(`/api/projects/${encodeURIComponent(project)}/focus-graph`,
      { params: Object.fromEntries(params) });
  }

  target(project: string, node: GraphNode): StudioTab | null {
    if (!node.open || node.type === 'group') return null;
    const registered = this.lookup.allProjects().find(item => item.displayName === project || item.id === project);
    const projectName = registered?.displayName ?? project;
    const workspaceId = registered?.workspaceId;
    if (node.type === 'card' && node.state !== 'planned') return { kind: 'task', taskKey: node.open };
    if (node.type === 'outcome' || node.type === 'guardrail')
      return { kind: 'team', personaId: `goals:${registered?.id ?? project}`, goalKey: node.open, workspaceId };
    if (node.type === 'persona') return { kind: 'team', personaId: node.open, workspaceId };
    if (node.type === 'report' && node.reportPersona)
      return { kind: 'team', personaId: node.reportPersona, reportId: node.open, workspaceId };
    return { kind: 'workbench', projectName, projectId: registered?.id, workbenchId: node.open,
      objectFocus: node.type === 'document' ? undefined : node.id };
  }

  href(tab: StudioTab, node?: GraphNode): string | null {
    const id = tab.kind === 'graph' && tab.projectName ? this.lookup.getProjectDisplay(tab.projectName).id : null;
    const route = studioRouteForTab(tab, node?.key ?? node?.open ?? null, id);
    return route ? '#' + route : null;
  }

  open(tab: StudioTab, event?: MouseEvent): void {
    if (event?.ctrlKey || event?.metaKey || event?.shiftKey || event?.altKey) return;
    event?.preventDefault();
    this.tabs.open(tab);
  }
}

export function graphStateLabel(node: GraphNode): string {
  if (node.stateLabel) return node.stateLabel;
  if (!node.state) return '';
  if (node.type === 'card' && node.state !== 'planned') return laneName(node.state);
  return node.state.charAt(0).toUpperCase() + node.state.slice(1).replaceAll('-', ' ');
}
