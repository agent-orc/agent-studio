import { DatePipe } from '@angular/common';
import {
  ChangeDetectionStrategy, Component, Directive, ElementRef, Injector, OnDestroy, ViewContainerRef, ViewEncapsulation,
  afterNextRender, computed, inject, input, signal, type ComponentRef,
} from '@angular/core';
import { Subscription } from 'rxjs';
import type { GraphNeighbourhood } from '../../focus-graph.model';
import { FocusGraphService } from '../../focus-graph.service';
import { referenceMetadata, type GraphReference } from '../graph-reference';
import { positionReferencePopover } from '../reference-popover-position';

@Component({
  selector: 'app-graph-preview',
  imports: [DatePipe],
  changeDetection: ChangeDetectionStrategy.OnPush,
  encapsulation: ViewEncapsulation.ShadowDom,
  templateUrl: './graph-preview.html',
  styleUrl: './graph-preview.scss',
  host: { popover: 'manual', role: 'tooltip', '[attr.id]': 'id()', '[attr.data-testid]': 'testId()' },
})
export class GraphPreviewComponent {
  readonly reference = input.required<GraphReference>();
  readonly id = input.required<string>();
  readonly testId = input('graph-reference-preview');
  readonly graph = signal<GraphNeighbourhood | null | undefined>(undefined);
  readonly metadata = computed(() => {
    const graph = this.graph();
    return graph ? referenceMetadata(graph) : null;
  });
}

let nextPreview = 0;

@Directive({
  selector: '[appGraphPreview]',
  host: {
    '(pointerenter)': 'enter($event)',
    '(pointerleave)': 'leave()',
    '(focus)': 'focus()',
    '(blur)': 'blur()',
  },
})
export class GraphPreviewDirective implements OnDestroy {
  readonly reference = input.required<GraphReference | null>({ alias: 'appGraphPreview' });
  readonly previewTestId = input('graph-reference-preview');
  private readonly injector = inject(Injector);
  private readonly container = inject(ViewContainerRef);
  private readonly anchor = inject<ElementRef<HTMLElement>>(ElementRef).nativeElement;
  private panel?: ComponentRef<GraphPreviewComponent>;
  private request?: Subscription;
  private listeners?: AbortController;
  private timer?: ReturnType<typeof setTimeout>;
  private hovered = false;
  private focused = false;
  private previousDescription: string | null = null;

  enter(event: PointerEvent): void {
    if (event.pointerType === 'touch') return;
    this.hovered = true;
    clearTimeout(this.timer);
    if (!this.panel) this.timer = setTimeout(() => this.show(), 250);
  }

  leave(): void {
    this.hovered = false;
    this.scheduleClose();
  }

  focus(): void {
    this.focused = true;
    this.show();
  }

  blur(): void {
    this.focused = false;
    if (!this.hovered) this.close();
  }

  close(): void {
    clearTimeout(this.timer);
    this.request?.unsubscribe();
    this.listeners?.abort();
    if (!this.panel) return;
    this.panel.destroy();
    this.panel = undefined;
    if (this.previousDescription) this.anchor.setAttribute('aria-describedby', this.previousDescription);
    else this.anchor.removeAttribute('aria-describedby');
  }

  ngOnDestroy(): void {
    this.close();
  }

  private scheduleClose(): void {
    clearTimeout(this.timer);
    if (!this.hovered && !this.focused) this.timer = setTimeout(() => this.close(), 120);
  }

  private show(): void {
    clearTimeout(this.timer);
    const reference = this.reference();
    if (!reference || this.panel || !this.anchor.isConnected) return;
    const client = this.injector.get(FocusGraphService, null);
    const panel = this.container.createComponent(GraphPreviewComponent);
    this.panel = panel;
    const id = `graph-reference-preview-${++nextPreview}`;
    panel.setInput('id', id);
    panel.setInput('reference', reference);
    panel.setInput('testId', this.previewTestId());
    panel.changeDetectorRef.detectChanges();
    const host = panel.location.nativeElement as HTMLElement;
    this.previousDescription = this.anchor.getAttribute('aria-describedby');
    this.anchor.setAttribute('aria-describedby', [this.previousDescription, id].filter(Boolean).join(' '));
    this.listeners = new AbortController();
    const { signal: listenerSignal } = this.listeners;
    this.anchor.ownerDocument.defaultView?.addEventListener('resize', () => this.close(), { signal: listenerSignal });
    this.anchor.ownerDocument.addEventListener('keydown', event => {
      if (event.key === 'Escape') this.close();
    }, { signal: listenerSignal });
    host.addEventListener('pointerenter', () => clearTimeout(this.timer));
    host.addEventListener('pointerleave', () => this.scheduleClose());
    host.showPopover();
    positionReferencePopover(host, this.anchor);
    if (!client) {
      panel.instance.graph.set(null);
      return;
    }
    this.request = client.preview(reference.project, reference.focus).subscribe(graph => {
      panel.instance.graph.set(graph);
      afterNextRender(() => {
        if (this.panel === panel) positionReferencePopover(host, this.anchor);
      }, { injector: this.injector });
    });
  }
}
