import { HttpClient } from '@angular/common/http';
import { inject, Injectable } from '@angular/core';
import { catchError, of, shareReplay, type Observable } from 'rxjs';
import { laneName } from '../../models/lane-presentation';
import { ProjectLookupService } from '../../services/project-lookup.service';
import { studioRouteForTab } from '../../core/navigation/studio-route';
import { StudioTabStateService } from '../../core/navigation/studio-tab-state.service';
import type { StudioTab } from '../../core/navigation/studio-tab';
import { graphQuery, type GraphOptions } from '../../core/navigation/graph-route-options';
import { type GraphNeighbourhood, type GraphNode } from './focus-graph.model';

@Injectable({ providedIn: 'root' })
export class FocusGraphService {
  private readonly http = inject(HttpClient);
  private readonly lookup = inject(ProjectLookupService);
  private readonly tabs = inject(StudioTabStateService);

  private readonly previews = new Map<string, Observable<GraphNeighbourhood | null>>();

  mentions(project: string, search: string) {
    return this.http.get<GraphNeighbourhood>(this.endpoint(project),
      { params: { mentions: true, q: search, budget: 50 } });
  }

  mentionHref(project: string, focus: string): string {
    return this.href({ kind: 'graph', projectName: project, options: { focus } }) + '&mention=1';
  }

  preview(project: string, focus: string): Observable<GraphNeighbourhood | null> {
    const registered = this.lookup.allProjects().find(item => item.displayName === project || item.id === project);
    const key = JSON.stringify([(registered?.id ?? project).toLowerCase(), focus.toLowerCase()]);
    let request = this.previews.get(key);
    if (!request) {
      request = this.read(project, {
        focus, depth: '1',
        relations: 'owns,contributes to,serves,contains,shapes,uses as criterion,then held as,measures,changes document',
      }, true).pipe(catchError(() => of(null)), shareReplay({ bufferSize: 1, refCount: false }));
      this.previews.set(key, request);
    }
    return request;
  }

  private endpoint(project: string): string {
    return `/api/projects/${encodeURIComponent(project)}/focus-graph`;
  }

  read(project: string, options: GraphOptions, lineage = false) {
    const params = graphQuery(options);
    if (lineage) params.set('lineage', 'true');
    return this.http.get<GraphNeighbourhood>(this.endpoint(project),
      { params: Object.fromEntries(params) });
  }

  target(project: string, node: GraphNode): StudioTab | null {
    if (!node.open || node.type === 'group') return null;
    const registered = this.lookup.allProjects().find(item => item.displayName === project || item.id === project);
    const projectName = registered?.displayName ?? project;
    const workspaceId = registered?.workspaceId;
    if (node.type === 'card' && node.state !== 'planned') return { kind: 'task', taskKey: node.open };
    if (node.type === 'outcome' || node.type === 'guardrail')
      return { kind: 'team', teamMemberId: `goals:${registered?.id ?? project}`, goalKey: node.open, workspaceId };
    if (node.type === 'team-member') return { kind: 'team', teamMemberId: node.open, workspaceId };
    if (node.type === 'report' && node.reportTeamMember)
      return { kind: 'team', teamMemberId: node.reportTeamMember, reportId: node.open, workspaceId };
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
