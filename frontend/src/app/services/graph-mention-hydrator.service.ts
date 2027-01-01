import {
  ApplicationRef, ComponentRef, EnvironmentInjector, Injectable, createComponent, inject,
} from '@angular/core';
import { GraphMentionChipComponent } from '../features/focus-graph/references/graph-mention-chip/graph-mention-chip';
import { RenderedReferenceHydrator } from './rendered-reference-hydrator';

const ROOTS = 'cac-markdown, [data-dossier-reference-scope]';
const SELECTOR = 'a[href^="#/projects/"][href*="mention=1"]';
const HOST = 'app-graph-mention-chip';

@Injectable({ providedIn: 'root' })
export class GraphMentionHydratorService extends RenderedReferenceHydrator {
  private readonly app = inject(ApplicationRef);
  private readonly injector = inject(EnvironmentInjector);
  private readonly components = new Map<HTMLElement, ComponentRef<GraphMentionChipComponent>>();

  protected override scan(): void {
    for (const root of this.collectRoots(ROOTS)) {
      for (const anchor of root.querySelectorAll<HTMLAnchorElement>(SELECTOR)) {
        const match = /^#\/projects\/([^/?#]+)\/graph\?(.+)$/.exec(anchor.getAttribute('href') ?? '');
        if (!match || !anchor.isConnected || anchor.closest(HOST)) continue;
        const params = new URLSearchParams(match[2]);
        const focus = params.get('focus');
        if (params.get('mention') !== '1' || !focus || !/^(document|report|decision|planned|card|goal|teamMember):/.test(focus)) continue;
        let project: string;
        try { project = decodeURIComponent(match[1]); }
        catch { continue; }
        const frame = anchor.ownerDocument;
        if (frame !== document) this.prepareFrameStyles(frame, 'graphMentionStyles', { copyStudioTheme: true });
        const host = frame.createElement(HOST);
        const component = createComponent(GraphMentionChipComponent, {
          hostElement: host, environmentInjector: this.injector,
        });
        component.setInput('reference', { project, focus, title: anchor.textContent });
        this.app.attachView(component.hostView);
        anchor.replaceWith(host);
        component.changeDetectorRef.detectChanges();
        this.components.set(host, component);
      }
    }
  }

  protected override cleanup(records: readonly MutationRecord[]): void {
    this.cleanupComponents(records, HOST, this.components, this.app);
  }
}
