import { DestroyRef, Directive, ElementRef, HostListener, effect, inject, input, signal, untracked } from '@angular/core';
import { DossierAnchorRequestService } from '../../../../services/dossier-anchor-request.service';
import {
  ISOLATED_HTML_ANCHORS_READY_MESSAGE,
  ISOLATED_HTML_SCROLL_ANCHOR_MESSAGE,
} from '../../../../services/sandboxed-html.util';

interface FrameAnchors { readonly workbenchId: string; readonly ids: readonly string[] }

/**
 * AGT-4756: a decision or slice link asks the Dossier view for one anchor. The
 * document lives in a sandboxed frame, so this directive waits until the frame
 * reports that the anchor exists, then asks the frame to scroll to it. This
 * also works when the Dossier was already open.
 */
@Directive({ selector: 'iframe[appDossierFrameAnchors]', standalone: true })
export class DossierFrameAnchorsDirective {
  readonly projectName = input.required<string>({ alias: 'appDossierFrameAnchors' });
  readonly dossierFrameAnchorsId = input.required<string>();
  private readonly frame = inject<ElementRef<HTMLIFrameElement>>(ElementRef).nativeElement;
  private readonly requests = inject(DossierAnchorRequestService);
  /** Anchors of the loaded document; null while a new document loads. */
  private readonly anchors = signal<FrameAnchors | null>(null);

  constructor() {
    // A new document reports its own anchors once loaded.
    const observer = new MutationObserver(() => this.anchors.set(null));
    observer.observe(this.frame, { attributes: true, attributeFilter: ['srcdoc'] });
    inject(DestroyRef).onDestroy(() => observer.disconnect());
    effect(() => {
      const anchors = this.anchors();
      const workbenchId = this.dossierFrameAnchorsId();
      const wanted = this.requests.wanted(this.projectName(), workbenchId);
      if (!anchors || anchors.workbenchId !== workbenchId || !wanted || !anchors.ids.includes(wanted)) return;
      untracked(() => {
        this.requests.clear();
        this.frame.contentWindow?.postMessage({ type: ISOLATED_HTML_SCROLL_ANCHOR_MESSAGE, id: wanted }, '*');
      });
    });
  }

  @HostListener('window:message', ['$event'])
  onFrameMessage(event: MessageEvent): void {
    if (event.source !== this.frame.contentWindow) return;
    const message = event.data as { type?: unknown; anchors?: unknown } | null;
    if (message?.type !== ISOLATED_HTML_ANCHORS_READY_MESSAGE || !Array.isArray(message.anchors)) return;
    this.anchors.set({
      workbenchId: untracked(this.dossierFrameAnchorsId),
      ids: message.anchors.filter((id): id is string => typeof id === 'string'),
    });
  }
}
