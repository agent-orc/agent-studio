import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { ChangeDetectionStrategy, Component, ElementRef, computed, effect, inject, input, output, signal, viewChild } from '@angular/core';
import { DomSanitizer, type SafeResourceUrl } from '@angular/platform-browser';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import { ProjectDocsService } from '../../../../services/project-docs.service';
import {
  PREVIEW_SANDBOX, PREVIEW_VIEWPORTS, fitScale, previewAddress, previewFileUrl,
  type ConceptPreview, type PreviewViewport,
} from '../concept-preview.model';

/**
 * One embedded browser frame of the Concept tab (AGT-5027): a browser bar with
 * the address, reload, viewport width, source view (HTML files), open in a new
 * tab and maximize. Every frame is sandboxed with `allow-scripts` only, so the
 * previewed HTML runs on an opaque origin, never with the Studio's.
 */
@Component({
  selector: 'app-concept-preview-frame',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [AppTooltipDirective, SegmentedControlComponent],
  templateUrl: './concept-preview-frame.component.html',
  styleUrl: './concept-preview-frame.component.scss',
})
export class ConceptPreviewFrameComponent {
  private readonly docs = inject(ProjectDocsService);
  private readonly sanitizer = inject(DomSanitizer);

  readonly preview = input.required<ConceptPreview>();
  readonly projectName = input.required<string>();
  readonly workbenchId = input.required<string>();
  /** `Left` or `Right` in the comparison; null for the single frame. */
  readonly label = input<string | null>(null);
  readonly height = input.required<number>();
  readonly maximized = input(false);
  readonly maximize = output<void>();

  readonly viewportOptions: readonly SegmentedOption<PreviewViewport['id']>[] = PREVIEW_VIEWPORTS.map(option => ({
    value: option.id, label: option.label, testid: `concept-preview-viewport-${option.id}`,
    tooltip: option.width ? `${option.width} pixels wide` : 'Fit the frame',
  }));
  readonly viewport = signal<PreviewViewport>(PREVIEW_VIEWPORTS[0]);
  /** Bumped by reload; the frame is created anew for each value. */
  readonly reloads = signal(0);
  readonly showSource = signal(false);
  readonly source = signal<string | null>(null);
  readonly sourceState = signal<'idle' | 'loading' | 'error'>('idle');

  private readonly htmlFrame = viewChild<ElementRef<HTMLIFrameElement>>('htmlFrame');
  private readonly stage = viewChild<ElementRef<HTMLElement>>('stage');
  /** The stage's inner width; a fixed viewport wider than it is scaled down to fit (UI-1). */
  readonly stageWidth = signal(0);
  readonly scale = computed(() => fitScale(this.viewport().width, this.stageWidth()));

  readonly address = computed(() => previewAddress(this.preview()));
  readonly hasSource = computed(() => this.preview().kind !== 'url');
  readonly fileUrl = computed(() => {
    const preview = this.preview();
    return preview.kind === 'file' && preview.path
      ? previewFileUrl(this.projectName(), this.workbenchId(), preview.path) : null;
  });
  /** The address a src frame loads; the model allows only the file route, https URLs and Studio paths. */
  readonly frameSrc = computed<SafeResourceUrl | null>(() => {
    const preview = this.preview();
    const target = preview.kind === 'file' ? this.fileUrl() : preview.kind === 'url' ? preview.url : null;
    return target ? this.sanitizer.bypassSecurityTrustResourceUrl(target) : null;
  });
  readonly frameTitle = computed(() => `Preview of ${this.preview().title}`);

  private readonly measure = effect(onCleanup => {
    const stage = this.stage()?.nativeElement;
    if (!stage || typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(entries => this.stageWidth.set(entries[0]?.contentRect.width ?? 0));
    observer.observe(stage);
    onCleanup(() => observer.disconnect());
  });

  private readonly resetForPreview = effect(() => {
    void this.preview().id;
    this.showSource.set(false);
    this.source.set(null);
    this.sourceState.set('idle');
  });

  // Session HTML goes in as srcdoc through the DOM, so Angular's sanitizer
  // never strips it; the sandbox keeps it on an opaque origin.
  private readonly writeSrcdoc = effect(() => {
    const frame = this.htmlFrame()?.nativeElement;
    const preview = this.preview();
    if (frame && preview.kind === 'html') frame.srcdoc = preview.html ?? '';
  });

  setViewport(id: PreviewViewport['id']): void {
    this.viewport.set(PREVIEW_VIEWPORTS.find(option => option.id === id) ?? PREVIEW_VIEWPORTS[0]);
  }

  reload(): void {
    this.reloads.update(value => value + 1);
    if (this.showSource() && this.preview().kind === 'file') this.loadSource();
  }

  toggleSource(): void {
    const show = !this.showSource();
    this.showSource.set(show);
    if (show && this.source() === null) this.loadSource();
  }

  openInTab(): void {
    const preview = this.preview();
    if (preview.kind === 'html') {
      openSandboxedTab(preview.title, preview.html ?? '');
      return;
    }
    const target = preview.kind === 'file' ? this.fileUrl() : preview.url;
    if (target) window.open(target, '_blank', 'noopener,noreferrer');
  }

  private loadSource(): void {
    const preview = this.preview();
    if (preview.kind === 'html') {
      this.source.set(preview.html ?? '');
      return;
    }
    const url = this.fileUrl();
    if (!url) return;
    this.sourceState.set('loading');
    this.docs.getWorkbenchPreviewSource(url).subscribe({
      next: text => {
        if (this.preview().id !== preview.id) return;
        this.source.set(text);
        this.sourceState.set('idle');
      },
      error: () => {
        if (this.preview().id !== preview.id) return;
        this.sourceState.set('error');
      },
    });
  }
}

/**
 * Session HTML has no server address. A blob URL would carry the Studio's
 * origin, so the new tab gets an empty page that holds the HTML in a frame
 * with the same sandbox as the Concept tab.
 */
function openSandboxedTab(title: string, html: string): void {
  const tab = window.open('', '_blank');
  if (!tab) return;
  tab.opener = null;
  const page = tab.document;
  page.title = title;
  page.body.style.margin = '0';
  const frame = page.createElement('iframe');
  frame.setAttribute('sandbox', PREVIEW_SANDBOX);
  frame.setAttribute('referrerpolicy', 'no-referrer');
  frame.title = title;
  frame.style.cssText = 'border:0;width:100vw;height:100vh;display:block';
  frame.srcdoc = html;
  page.body.append(frame);
}
