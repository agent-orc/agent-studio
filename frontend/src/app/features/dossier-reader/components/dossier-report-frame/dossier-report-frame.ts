import {
  ChangeDetectionStrategy, Component, ElementRef, HostListener, computed, effect, inject, input, output, untracked, viewChild,
} from '@angular/core';
import { MarkdownViewComponent } from 'coding-agent-chat/markdown';
import { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import { StudioTabStateService } from '../../../../core/navigation/studio-tab-state.service';
import type { WorkbenchDecisionResponse, WorkbenchDocument } from '../../../../models/project-docs.model';
import { ProjectDocsService } from '../../../../services/project-docs.service';
import {
  ISOLATED_HTML_LINK_MESSAGE, WORKBENCH_DECISION_CHANGE_MESSAGE, WORKBENCH_DECISION_FOCUS_ACTION_MESSAGE,
  WORKBENCH_DECISION_HYDRATE_MESSAGE, WORKBENCH_DECISION_READY_MESSAGE, WORKBENCH_DECISION_REVEAL_MESSAGE,
  buildIsolatedHtmlSrcdoc, openIsolatedHtmlExternalLink, resolveIsolatedHtmlNavigation,
} from '../../../../services/sandboxed-html.util';
import {
  ISOLATED_HTML_READING_PROGRESS_MESSAGE, ISOLATED_HTML_READING_READY_MESSAGE, ISOLATED_HTML_READING_SET_MESSAGE,
  READING_HEADINGS,
} from '../../../../services/sandboxed-html-reading';
import { resolveWikiImageSrc } from '../../../../services/wiki-image-resolver';
import { containScrollKeys } from '../../../../utils/contain-scroll-keys';
import { rootColorScheme } from '../../state/root-color-scheme';

/** Reading mode of the phone reader (AGT-5396). */
export interface ReportReading {
  /** Text size as a CSS length, for example `17px`. */
  readonly size: string;
  /** Where the report opens, from 0 (start) to 1 (end); read once when the report has loaded. */
  readonly position: number;
  /** The heading the report opens at instead: its id and its place among the headings. */
  readonly heading: { readonly id: string; readonly index: number } | null;
}

const TABBABLE = 'a[href],button,input,select,textarea,[tabindex]:not([tabindex="-1"])';

/**
 * UI-1 (UI-D1, UI-D3): the Dossier as it was delivered, read in full. The HTML
 * entry runs in a sandboxed frame (`allow-scripts` only, deny-by-default CSP)
 * whose inline decision controls publish every change and take the shared
 * decision state back, so the report and the decision rail show one state. A
 * Markdown entry renders with the Wiki Markdown renderer. No text extract.
 */
@Component({
  selector: 'app-dossier-report-frame',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [MarkdownViewComponent],
  templateUrl: './dossier-report-frame.html',
  styleUrl: './dossier-report-frame.scss',
})
export class DossierReportFrameComponent {
  private readonly docs = inject(ProjectDocsService);
  private readonly tabs = inject(StudioTabStateService);
  private readonly confirmDialog = inject(ConfirmDialogService);

  readonly projectName = input.required<string>();
  readonly document = input.required<WorkbenchDocument>();
  /** The answers the inline controls show; a change from the rail re-hydrates the report. */
  readonly responses = input<readonly WorkbenchDecisionResponse[]>([]);
  /** True when the inline controls only show the state, for example outside Human review. */
  readonly readonly = input(false);
  /** Set by the phone reader: one text size, a page margin, and the place to open at. Null on the desktop. */
  readonly reading = input<ReportReading | null>(null);
  /** How far the person has read in reading mode, from 0 to 1. */
  readonly readingProgress = output<number>();
  /** A link to another page of the repository in reading mode; the host opens it. Path below `docs/`, or null for any other place. */
  readonly pageLink = output<string | null>();
  /** The raw answer set the report published after an inline change; the host validates it. */
  readonly choicesChange = output<unknown>();

  private readonly frame = viewChild<ElementRef<HTMLIFrameElement>>('reportFrame');
  private readonly markdownRegion = viewChild<ElementRef<HTMLElement>>('markdownRegion');
  private readonly readingMode = computed(() => this.reading() !== null);
  readonly colorScheme = rootColorScheme();
  readonly containScrollKeys = containScrollKeys;
  /** What the frame shows now, so its own change is not sent back while the owner types. */
  private shown: string | null = null;

  readonly markdownEntry = computed(() => this.document().workbench.entryFormat === 'markdown');
  readonly title = computed(() => `Report: ${this.document().workbench.title}`);
  readonly assetResolver = computed(() => {
    const project = this.projectName();
    const entryPath = this.document().workbench.entryPath;
    const docRelPath = entryPath?.startsWith('docs/') ? entryPath.slice('docs/'.length) : null;
    return docRelPath
      ? (src: string) => resolveWikiImageSrc(src, docRelPath, rel => this.docs.wikiAssetUrl(project, rel)) : null;
  });
  /** A string, so a reload of the same delivery keeps the frame and its scroll position. */
  readonly srcdoc = computed(() => this.markdownEntry() ? '' : buildIsolatedHtmlSrcdoc(this.document().html ?? '', {
    workbenchDecisions: true,
    documentPattern: this.document().workbench.pattern === 'ui' ? 'ui' : 'concept',
    colorScheme: this.colorScheme(),
    reading: this.readingMode(),
    resolveAssetSrc: this.assetResolver() ?? undefined,
  }));

  constructor() {
    // The single HTML sink of the reader: the fixed wrapper goes in as a native
    // string so Angular cannot strip the artifact's inline scripts.
    effect(() => {
      const frame = this.frame()?.nativeElement;
      const srcdoc = this.srcdoc();
      if (!frame) return;
      frame.style.colorScheme = this.colorScheme();
      frame.srcdoc = srcdoc;
      this.shown = null;
    });
    effect(() => {
      if (this.shown === shownKey(this.responses(), this.readonly())) return;
      untracked(() => this.hydrate());
    });
    // A new text size keeps the place; the place itself is sent when the report has loaded.
    effect(() => {
      const size = this.reading()?.size;
      if (size) this.post({ type: ISOLATED_HTML_READING_SET_MESSAGE, size });
    });
    effect(onCleanup => {
      const region = this.markdownRegion()?.nativeElement;
      if (region && this.readingMode()) onCleanup(untracked(() => this.readMarkdown(region)));
    });
  }

  /** Scrolls one inline question into view and marks it. */
  reveal(questionId: string): void {
    this.frame()?.nativeElement.contentWindow?.postMessage({ type: WORKBENCH_DECISION_REVEAL_MESSAGE, decisionId: questionId }, '*');
  }

  /** Puts the shared answers back over what the report shows, after a change the host did not take. */
  restore(): void {
    this.hydrate();
  }

  onFrameLoaded(): void {
    this.hydrate();
  }

  @HostListener('window:message', ['$event'])
  onFrameMessage(event: MessageEvent): void {
    const frame = this.frame()?.nativeElement;
    if (!frame?.contentWindow || event.source !== frame.contentWindow) return;
    const message = event.data as { type?: unknown; href?: unknown; button?: unknown; ctrlKey?: unknown;
      metaKey?: unknown; responses?: unknown; progress?: unknown } | null;
    if (message?.type === WORKBENCH_DECISION_READY_MESSAGE) {
      this.hydrate();
    } else if (message?.type === ISOLATED_HTML_READING_READY_MESSAGE) {
      const reading = this.reading();
      if (reading) this.post({ type: ISOLATED_HTML_READING_SET_MESSAGE, size: reading.size, position: reading.position,
        anchor: reading.heading?.id ?? null });
    } else if (message?.type === ISOLATED_HTML_READING_PROGRESS_MESSAGE) {
      if (this.readingMode() && typeof message.progress === 'number' && message.progress >= 0 && message.progress <= 1)
        this.readingProgress.emit(message.progress);
    } else if (message?.type === WORKBENCH_DECISION_CHANGE_MESSAGE) {
      if (this.readonly()) return;
      this.shown = shownKey(message.responses, false);
      this.choicesChange.emit(message.responses);
    } else if (message?.type === WORKBENCH_DECISION_FOCUS_ACTION_MESSAGE) {
      focusAfter(frame);
    } else if (message?.type === ISOLATED_HTML_LINK_MESSAGE && typeof message.href === 'string') {
      this.followLink(message.href, message.button === 1 || message.ctrlKey === true || message.metaKey === true);
    }
  }

  /** A link in a Markdown report crosses the same boundary as a link in the HTML frame. */
  onMarkdownLink(event: MouseEvent): void {
    const href = (event.target as Element | null)?.closest?.('a[href]')?.getAttribute('href');
    if (this.readingMode() && href?.startsWith('#')) {
      // The address names the open document; a link inside it must not replace that.
      event.preventDefault();
      const target = href.length > 1 ? this.markdownRegion()?.nativeElement.querySelector(`[id="${CSS.escape(href.slice(1))}"]`) : null;
      if (target) target.scrollIntoView({ block: 'start' });
      else if (href.startsWith('#/')) this.pageLink.emit(null);
      return;
    }
    if (!href || href.startsWith('#')) return;
    event.preventDefault();
    this.followLink(href, event.button === 1 || event.ctrlKey || event.metaKey);
  }

  private followLink(href: string, newTab: boolean): void {
    const navigation = resolveIsolatedHtmlNavigation(this.document().workbench.entryPath, href);
    if (navigation?.kind === 'external') {
      void openIsolatedHtmlExternalLink(this.confirmDialog, navigation.url);
      return;
    }
    const page = navigation?.relPath.replace(/^docs\//i, '');
    if (this.readingMode()) {
      this.pageLink.emit(page || null);
      return;
    }
    if (navigation?.kind === 'wiki' && page) this.tabs.open({
      kind: 'hub', projectName: this.projectName(), section: 'wiki', wikiTarget: { kind: 'page', relPath: page },
    }, newTab ? 'new' : 'replace-current');
  }

  private post(message: unknown): void {
    this.frame()?.nativeElement.contentWindow?.postMessage(message, '*');
  }

  /** The reading mode of a Markdown report: opens at the stored place and reports how far the person has read. */
  private readMarkdown(region: HTMLElement): () => void {
    const { position, heading } = this.reading()!;
    const range = () => region.scrollHeight - region.clientHeight;
    let moved = false;
    let own = 0;
    let timer: ReturnType<typeof setTimeout> | undefined;
    const report = () => {
      timer ??= setTimeout(() => {
        timer = undefined;
        this.readingProgress.emit(range() <= 1 ? 1 : Math.max(0, Math.min(1, region.scrollTop / range())));
      }, 120);
    };
    // Pictures arrive late and move the text; the place is kept until the person scrolls.
    const place = () => {
      if (!moved) {
        const target = heading ? region.querySelectorAll<HTMLElement>(READING_HEADINGS)[heading.index] : null;
        if (target) region.scrollTop += target.getBoundingClientRect().top - region.getBoundingClientRect().top;
        else region.scrollTop = position * Math.max(0, range());
        own = region.scrollTop;
      }
      report();
    };
    region.style.overflowAnchor = 'none';
    const move = () => {
      moved = true;
      region.style.overflowAnchor = '';
    };
    const scrolled = () => {
      // A screen reader scrolls without a touch, a wheel or a key.
      if (!moved && Math.abs(region.scrollTop - own) > 2) move();
      report();
    };
    const moves = ['touchstart', 'wheel', 'keydown', 'pointerdown'] as const;
    for (const type of moves) region.addEventListener(type, move, { passive: true });
    region.addEventListener('scroll', scrolled, { passive: true });
    const observer = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(place);
    for (const child of Array.from(region.children)) observer?.observe(child);
    return () => {
      clearTimeout(timer);
      observer?.disconnect();
      region.removeEventListener('scroll', scrolled);
      for (const type of moves) region.removeEventListener(type, move);
    };
  }

  private hydrate(): void {
    const target = this.frame()?.nativeElement.contentWindow;
    if (!target) return;
    this.shown = shownKey(this.responses(), this.readonly());
    target.postMessage({
      type: WORKBENCH_DECISION_HYDRATE_MESSAGE,
      responses: this.responses(),
      readonly: this.readonly(),
    }, '*');
  }
}

function shownKey(responses: unknown, readonly: boolean): string {
  return `${readonly ? 'r' : 'w'}${JSON.stringify(responses)}`;
}

/** The frame cancels Tab on its last control; focus moves to the next control after the frame. */
function focusAfter(frame: HTMLIFrameElement): void {
  Array.from(frame.ownerDocument.querySelectorAll<HTMLElement>(TABBABLE))
    .find(element => element.tabIndex >= 0 && !element.matches(':disabled')
      && (frame.compareDocumentPosition(element) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0)?.focus();
}
