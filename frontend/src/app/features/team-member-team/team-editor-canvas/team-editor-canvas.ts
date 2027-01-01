import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, effect, ElementRef, input, output, signal, viewChild } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { RELATION_KINDS, TEAM_LAYERS, TEAM_RELATIONS, type RelationDraft, type TeamEditorMember, type TeamIssue, type TeamLayer, type TeamRelation } from '../team-editor.model';
import { teamGraph, teamOutline } from '../team-editor-layout';

interface ConnectionDrag { id: string; pointer: number; x: number; y: number; startX: number; startY: number }

@Component({
  selector: 'app-team-editor-canvas',
  imports: [AppTooltipDirective, NgTemplateOutlet, StatusIndicatorComponent],
  templateUrl: './team-editor-canvas.html',
  styleUrl: './team-editor-canvas.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamEditorCanvasComponent {
  readonly owner = input.required<string>();
  readonly ids = input.required<readonly string[]>();
  readonly members = input.required<ReadonlyMap<string, TeamEditorMember>>();
  readonly relations = input.required<readonly TeamRelation[]>();
  readonly selected = input<string | null>(null);
  readonly rights = input.required<ReadonlyMap<string, number>>();
  readonly issues = input.required<ReadonlyMap<string, TeamIssue[]>>();
  readonly disabled = input(false);
  readonly selectedChange = output<string>();
  readonly connect = output<RelationDraft>();

  private readonly viewport = viewChild<ElementRef<HTMLElement>>('viewport');
  private readonly width = signal(0);
  protected readonly layers = TEAM_LAYERS;
  protected readonly kinds = RELATION_KINDS;
  protected readonly relation = TEAM_RELATIONS;
  protected readonly visible = signal<ReadonlySet<TeamLayer>>(new Set(TEAM_LAYERS.map(layer => layer.id)));
  protected readonly outline = computed(() => teamOutline(this.ids(), this.relations()));
  protected readonly graph = computed(() => teamGraph(this.outline(), this.width(), this.relations()));
  protected readonly nodes = computed(() => this.graph().nodes.map(node => {
    const member = this.members().get(node.id);
    return {
      ...node,
      key: (node.external ? 'workspace:' : 'team:') + node.id,
      localId: node.external ? null : node.id,
      name: member?.name ?? node.id,
      role: member?.role ?? 'Unavailable team member',
    };
  }));
  protected readonly visibleEdges = computed(() => this.graph().edges.filter(edge => this.show(edge.relation.kind)));
  protected readonly drag = signal<ConnectionDrag | null>(null);
  protected readonly previewPath = computed(() => {
    const drag = this.drag();
    return drag ? `M ${drag.startX} ${drag.startY} L ${drag.x} ${drag.y}` : null;
  });


  constructor() {
    effect(onCleanup => {
      const viewport = this.viewport()?.nativeElement;
      if (!viewport) return;
      const observer = new ResizeObserver(() => this.width.set(viewport.clientWidth));
      observer.observe(viewport);
      onCleanup(() => observer.disconnect());
    });
  }

  protected toggle(layer: TeamLayer): void {
    this.visible.update(visible => {
      const next = new Set(visible);
      if (next.has(layer)) next.delete(layer);
      else next.add(layer);
      return next;
    });
  }

  protected show(kind: keyof typeof TEAM_RELATIONS): boolean {
    return this.visible().has(TEAM_RELATIONS[kind].layer);
  }

  protected select(id: string, fromOutline = false): void {
    this.selectedChange.emit(id);
    if (fromOutline) {
      const node = Array.from(this.viewport()?.nativeElement.querySelectorAll<HTMLElement>('[data-team-node]') ?? [])
        .find(element => element.dataset['teamNode'] === id);
      node?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
    }
  }

  protected start(event: PointerEvent, id: string): void {
    if (event.button !== 0 || !event.isPrimary || this.disabled()) return;
    const port = event.currentTarget as HTMLButtonElement;
    const bounds = port.getBoundingClientRect();
    const canvas = port.closest('.canvas')!.getBoundingClientRect();
    const x = bounds.x + bounds.width / 2 - canvas.x;
    const y = bounds.y + bounds.height / 2 - canvas.y;
    port.setPointerCapture(event.pointerId);
    this.drag.set({ id, pointer: event.pointerId, x, y, startX: x, startY: y });
  }

  protected move(event: PointerEvent): void {
    const drag = this.drag();
    if (drag?.pointer !== event.pointerId) return;
    const rect = (event.currentTarget as HTMLElement).closest('.canvas')!.getBoundingClientRect();
    this.drag.set({ ...drag, x: event.clientX - rect.x, y: event.clientY - rect.y });
  }

  protected finish(event: PointerEvent): void {
    const drag = this.drag();
    if (drag?.pointer !== event.pointerId) return;
    this.drag.set(null);
    const target = document.elementFromPoint(event.clientX, event.clientY)?.closest<HTMLElement>('[data-team-node]')?.dataset['teamNode'];
    if (target && target !== drag.id) this.connect.emit({ from: drag.id, to: target });
    else if (Math.hypot(drag.x - drag.startX, drag.y - drag.startY) < 8) this.openConnection(drag.id);
  }

  protected openConnection(id: string): void {
    this.connect.emit({ from: id, to: '' });
  }
}
