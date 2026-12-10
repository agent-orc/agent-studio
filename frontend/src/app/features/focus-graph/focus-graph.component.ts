import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import {
  afterRenderEffect, ChangeDetectionStrategy, Component, computed, DestroyRef, effect, ElementRef,
  inject, input, LOCALE_ID, signal, untracked,
} from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import { laneName } from '../../models/lane-presentation';
import { ProjectLookupService } from '../../services/project-lookup.service';
import { StudioTabStateService } from '../studio-shell/services/studio-tab-state.service';
import { layoutGraph } from './focus-graph-layout';
import {
  GRAPH_METRICS, GRAPH_TYPES, graphQuery,
  type GraphEdge, type GraphMetric, type GraphNeighbourhood, type GraphNode, type GraphOption, type GraphOptions, type GraphType,
} from './focus-graph.model';

@Component({
  selector: 'app-focus-graph',
  imports: [LoadingSurfaceComponent, SegmentedControlComponent],
  templateUrl: './focus-graph.component.html',
  styleUrl: './focus-graph.component.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class FocusGraphComponent {
  readonly projectName = input.required<string | null>();
  readonly projects = input<readonly string[]>([]);
  readonly options = input.required<GraphOptions>();

  private readonly http = inject(HttpClient);
  private readonly projectLookup = inject(ProjectLookupService);
  private readonly locale = inject(LOCALE_ID);
  private readonly tabs = inject(StudioTabStateService);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly retryCount = signal(0);
  private readonly breadcrumbs = signal<{ id: string; title: string }[]>([]);
  private readonly refocus = signal(false);
  private clickPending: ReturnType<typeof setTimeout> | undefined;
  private crumbProject: string | null = null;

  readonly graph = signal<GraphNeighbourhood | null>(null);
  readonly loading = signal(false);
  readonly error = signal('');
  readonly hovered = signal<string | null>(null);
  readonly focused = signal<string | null>(null);
  readonly zoom = signal(1);
  readonly nodes = computed(() => this.graph()?.nodes ?? []);
  readonly focus = computed(() => this.nodes()[0] ?? null);
  readonly trail = computed(() => this.breadcrumbs().slice(0, -1));
  readonly active = computed(() => this.hovered() ?? this.focused());
  readonly activeNode = computed(() => this.nodes().find(node => node.id === this.active()) ?? this.focus());
  readonly activeEdges = computed(() => (this.graph()?.edges ?? []).filter(edge =>
    edge.from === this.activeNode()?.id || edge.to === this.activeNode()?.id));
  readonly connected = computed(() => new Set(this.activeEdges().flatMap(edge => [edge.from, edge.to])));
  readonly layout = computed(() => layoutGraph(this.nodes(), this.graph()?.edges ?? []));
  readonly depthOptions = ['1', '2', '3'].map(value => ({ value, label: value }));
  readonly typeOptions = Object.entries(GRAPH_TYPES) as [GraphType, string][];
  readonly metricNames = GRAPH_METRICS;
  readonly outline = computed(() => [0, 1, 2, 3].map(ring => ({ ring, nodes: this.nodes().filter(node => node.ring === ring) })));
  readonly metricOptions = Object.entries(GRAPH_METRICS);
  readonly enabledTypes = computed(() => new Set(this.options().types?.split(',') ?? []));
  readonly hasFilters = computed(() => {
    const { types, kind, area, state, owner, from, until } = this.options();
    return !!(types || kind || area || state || owner || from || until);
  });
  readonly stateGroups = computed(() => ['document', 'card', 'goal'].map((type, index) => ({
    label: ['Document state', 'Card lane', 'Goal status'][index],
    options: (this.graph()?.facets.states ?? []).filter(option => option.value.startsWith(type + ':'))
      .map(option => ({ ...option, label: this.stateOption(type, option) })),
  })));
  readonly viewBox = computed(() => {
    const layout = this.layout();
    const anchor = this.zoom() === 1 ? layout.center
      : layout.points.find(point => point.node.id === this.focused()) ?? layout.center;
    const size = layout.size / this.zoom();
    return `${anchor.x - size / 2} ${anchor.y - size / 2} ${size} ${size}`;
  });

  constructor() {
    inject(DestroyRef).onDestroy(() => clearTimeout(this.clickPending));
    effect(onCleanup => {
      const project = this.projectName();
      const options = this.options();
      this.retryCount();
      if (project !== this.crumbProject) {
        this.crumbProject = project;
        this.breadcrumbs.set([]);
        this.graph.set(null);
        this.zoom.set(1);
      }
      this.error.set('');
      this.hovered.set(null);
      this.focused.set(null);
      if (!project) {
        this.loading.set(false);
        return;
      }
      this.loading.set(true);
      const params = Object.fromEntries(graphQuery(options));
      const sub = this.http.get<GraphNeighbourhood>(`/api/projects/${encodeURIComponent(project)}/focus-graph`, { params })
        .subscribe({
          next: graph => {
            this.graph.set(graph);
            this.recordFocus(graph.nodes[0]);
            this.loading.set(false);
          },
          error: (error: HttpErrorResponse) => {
            this.graph.set(null);
            this.loading.set(false);
            this.error.set(error.status === 404 ? 'This graph object could not be found.' : 'The graph could not be loaded.');
          },
        });
      onCleanup(() => sub.unsubscribe());
    });
    afterRenderEffect(() => {
      if (!this.refocus() || this.loading()) return;
      this.refocus.set(false);
      this.host.nativeElement.querySelector<HTMLElement | SVGElement>('[data-graph-focus]')?.focus();
    });
  }

  retry(): void { this.retryCount.update(count => count + 1); }

  changeProject(projectName: string): void {
    this.tabs.open({ kind: 'graph', projectName: projectName || null, options: {} });
  }

  changeOption(key: keyof GraphOptions, value: string): void {
    const options = { ...this.options(), focus: this.focus()?.id ?? this.options().focus, [key]: value || undefined };
    if (key !== 'metric') {
      delete options.expand;
      delete options.page;
    }
    this.update(options);
  }

  toggleType(type: GraphType): void {
    const types = new Set(this.enabledTypes());
    if (types.has(type)) types.delete(type);
    else types.add(type);
    this.changeOption('types', [...types].join(','));
  }

  resetFilters(): void {
    const { depth, metric } = this.options();
    this.update({ focus: this.focus()?.id ?? this.options().focus, depth, metric });
  }

  activate(node: GraphNode): void {
    if (node.type !== 'group') {
      this.goTo(node.id);
      return;
    }
    if (node.nextPage != null) {
      this.update({ ...this.options(), focus: this.focus()?.id,
        expand: String(node.ring), page: String(node.nextPage) });
    }
  }

  collapseCards(): void {
    this.update({ ...this.options(), expand: undefined, page: undefined });
  }

  goTo(id: string): void {
    if (this.focus()?.id === id && !this.error()) return;
    this.refocus.set(true);
    this.zoom.set(1);
    this.update({ ...this.options(), focus: id, expand: undefined, page: undefined });
  }

  back(): void {
    const previous = this.trail().at(-1);
    if (previous) this.goTo(previous.id);
  }

  changeZoom(delta: number): void {
    this.zoom.update(zoom => Math.min(3, Math.max(1, zoom + delta)));
  }

  clickNode(node: GraphNode, event: MouseEvent): void {
    clearTimeout(this.clickPending);
    if (event.detail > 1) return;
    if (node.type === 'group') this.activate(node);
    else this.clickPending = setTimeout(() => this.activate(node), 275);
  }

  open(node: GraphNode): void {
    clearTimeout(this.clickPending);
    const project = this.projectName();
    if (node.type === 'group') {
      this.activate(node);
    } else if (node.open && project) {
      if (node.type === 'card' && node.state !== 'planned') {
        this.tabs.open({ kind: 'task', taskKey: node.open });
      } else if (node.type === 'outcome' || node.type === 'guardrail' || node.type === 'persona') {
        const registered = this.projectLookup.allProjects().find(item => item.displayName === project);
        this.tabs.open(node.type === 'persona'
          ? { kind: 'team', personaId: node.open, workspaceId: registered?.workspaceId }
          : { kind: 'team', personaId: `goals:${registered?.id ?? project}`, goalKey: node.open,
            workspaceId: registered?.workspaceId });
      } else {
        this.tabs.open({ kind: 'workbench', projectName: project, workbenchId: node.open });
      }
    }
  }

  onNodeKey(event: KeyboardEvent, node: GraphNode): void {
    if (event.key === 'Enter' || event.key === ' ') {
      event.preventDefault();
      if (event.key === 'Enter') this.open(node);
      else {
        this.refocus.set(true);
        this.activate(node);
      }
      return;
    }
    if (!['ArrowRight', 'ArrowDown', 'ArrowLeft', 'ArrowUp'].includes(event.key)) return;
    event.preventDefault();
    const elements = [...this.host.nativeElement.querySelectorAll<SVGElement>('[data-graph-node]')];
    const index = elements.findIndex(element => element.dataset['graphNode'] === node.id);
    const direction = event.key === 'ArrowRight' || event.key === 'ArrowDown' ? 1 : -1;
    elements[(index + direction + elements.length) % elements.length]?.focus();
  }

  handleEscape(event: Event): void {
    if (!this.trail().length) return;
    event.preventDefault();
    event.stopPropagation();
    this.refocus.set(true);
    this.back();
  }

  isEdgeActive(edge: GraphEdge): boolean {
    const active = this.active();
    return edge.from === active || edge.to === active;
  }

  isDimmed(id: string): boolean {
    const active = this.active();
    return active !== null && active !== id && !this.connected().has(id);
  }

  isDisabled(node: GraphNode): boolean {
    return node.type === 'group' && node.nextPage === null;
  }

  metricOpacity(node: GraphNode): number {
    return 0.26 + 0.58 * ((node.value ?? 0) / (this.layout().max || 1));
  }

  typeLabel(node: GraphNode): string { return node.type === 'group' ? 'Card group' : GRAPH_TYPES[node.type]; }

  stateLabel(node: GraphNode): string {
    if (node.stateLabel) return node.stateLabel;
    return node.type === 'card' && node.state ? laneName(node.state) : this.humanize(node.state ?? '');
  }

  metricText(value: number, metric: GraphMetric): string {
    if (metric === 'cost') return new Intl.NumberFormat(this.locale,
      { style: 'currency', currency: 'USD', maximumFractionDigits: 6 }).format(value);
    if (metric === 'duration') {
      if (value >= 3600) return `${+(value / 3600).toFixed(1)} h`;
      if (value >= 60) return `${+(value / 60).toFixed(1)} min`;
      return `${+value.toFixed(1)} s`;
    }
    return `${value.toLocaleString(this.locale)} tokens`;
  }

  metricLabel(node: GraphNode): string {
    const metric = this.graph()?.metric.name ?? 'none';
    if (metric === 'none' || !['card', 'document', 'decision'].includes(node.type)) return '';
    if (node.value == null) return 'No data';
    return `${this.metricText(node.value, metric)}${node.partial ? ' · partial' : ''}`;
  }

  private stateOption(type: string, option: GraphOption): string {
    const state = option.value.split(':')[1];
    return type === 'card' && state !== 'planned' ? laneName(state) : this.humanize(option.label);
  }

  private humanize(value: string): string {
    return value.charAt(0).toUpperCase() + value.slice(1).replaceAll('-', ' ');
  }

  private recordFocus(node?: GraphNode): void {
    if (!node) return;
    this.breadcrumbs.update(trail => {
      const previous = trail.findIndex(entry => entry.id === node.id);
      return previous >= 0 ? trail.slice(0, previous + 1) : [...trail, { id: node.id, title: node.title }].slice(-20);
    });
  }

  private update(options: GraphOptions): void {
    const projectName = this.projectName();
    if (projectName) untracked(() => this.tabs.open({ kind: 'graph', projectName, options }));
  }
}
