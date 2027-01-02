import { ChangeDetectionStrategy, Component, ElementRef, computed, effect, inject, input, output, signal } from '@angular/core';
import { DomSanitizer, type SafeHtml } from '@angular/platform-browser';
import { TaskService } from '../../../../../services/task.service';
import { FileBodyCache } from './file-body-cache';
import { MarkdownRichEditorComponent } from '../../../../../components/markdown-rich-editor/markdown-rich-editor';
import { MarkdownViewComponent } from 'coding-agent-chat/markdown';
import { FileSourceHistoryComponent } from '../../../../../components/file-source-history/file-source-history.component';
import { TooltipDirective } from 'coding-agent-chat/shared';
import type { TaskArtifact, TaskArtifactKind } from '../../../../../models/task.model';
import { AspectJsonCardComponent } from './aspect-json-card/aspect-json-card.component';
import { parseAspectDocument, type AspectDocument } from './aspect-document.model';
import { cleanStepResultMarkdown } from '../pipeline-step-result/pipeline-step-result.util';
import {
  compareDocuments,
  documentAnchor,
  documentVerdictStatusTone,
  isResultDocument,
  presentDocument,
  type DocumentPresentation,
} from './document-presentation.util';
import { DocumentDetailsMenuComponent } from './document-details-menu/document-details-menu.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { ArchivedFilesManifestComponent } from '../../../../retention/components/archived-files-manifest/archived-files-manifest.component';
import type { IconName } from '../../../../../models/icon-name';
import { IconComponent } from '../../../../../components/icon/icon.component';

/**
 * Docs tab body. Renders supported documents directly in the job folder
 * (prompt + aspect verdicts + operator notes + HTML explorations) as a list of
 * cards. Outcome documents lead; prompts and raw artifacts remain available
 * afterwards.
 *
 * Expand / collapse rules (F48):
 *   - Result documents start expanded so their rendered conclusions are
 *     immediately visible; prompts and raw artifacts start as previews.
 *     Below the full brief the prompt shows only its header, because its
 *     text already stands in the panels above.
 *   - Polling may replace the artifact objects or add files without changing
 *     expansion state. State resets only when a different task is opened.
 *
 * Editing rule: only the prompt card is editable. The card flips from
 * the rendered markdown view to {@link MarkdownRichEditorComponent} when
 * the user clicks Edit, and back on save. Aspect / note / other files
 * stay read-only in this scope.
 *
 * Content fetch: the artifact manifest already contains size + mtime
 * but no body. Content is fetched lazily per file through
 * `TaskService.readJobFile` and cached in {@link fileContent}; the prompt
 * body is supplied by the parent (it's already part of `TaskDetail`).
 */
@Component({
  selector: 'app-files-pane',
  host: { '(click)': 'onDocumentBodyClick($event)' },
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [IconComponent, FileSourceHistoryComponent, MarkdownRichEditorComponent, MarkdownViewComponent, TooltipDirective, AspectJsonCardComponent, DocumentDetailsMenuComponent, ArchivedFilesManifestComponent, StatusIndicatorComponent],
  templateUrl: './files-pane.component.html',
  styleUrl: './files-pane.component.scss',
})
export class FilesPaneComponent {
  readonly verdictStatusTone = documentVerdictStatusTone;
  private readonly fileBodies = new FileBodyCache(inject(TaskService));
  private readonly sanitizer = inject(DomSanitizer);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  readonly artifacts = input<TaskArtifact[]>([]);
  /** Prefilled body for `prompt.md` so we don't re-fetch what `TaskDetail` already loaded. */
  readonly promptContent = input<string>('');
  readonly jobId = input<string | null>(null);
  readonly briefFirst = input(false);
  readonly active = input(true);
  readonly archived = input(false);
  readonly watchPath = input<string | null>(null);
  readonly isRunning = input(false);
  readonly focusRequest = input<{ kind?: TaskArtifactKind; fileName?: string; requestId: number } | null>(null);
  readonly save = output<string>();
  readonly documentRequested = output<string>();
  /** File names whose card is currently expanded. */
  private readonly expanded = signal<Set<string>>(new Set());
  private readonly rawVisible = signal<Set<string>>(new Set());
  private readonly historyVisible = signal<Set<string>>(new Set());
  private readonly editingPrompt = signal(false);
  private readonly initialized = new Set<string>();
  /**
   * Memoised parse of structured `aspect-*.json` bodies, keyed by file name.
   * Re-parsed only when the cached raw body changes, so the OnPush template
   * can call {@link aspectDoc} per change-detection without re-running
   * `JSON.parse` every cycle.
   */
  private readonly aspectDocCache = new Map<string, { raw: string; doc: AspectDocument | null }>();
  private readonly htmlDocCache = new Map<string, { raw: string; doc: SafeHtml }>();
  private readonly presentationCache = new Map<string, { raw: string; value: DocumentPresentation }>();

  readonly orderedArtifacts = computed(() => {
    const files = [...this.artifacts()];
    if (this.briefFirst() && !files.some(file => file.kind === 'prompt')) {
      files.push({ name: 'prompt.md', kind: 'prompt', sizeBytes: 0, mtime: '' });
    }
    const requested = this.focusRequest()?.fileName;
    if (requested && !files.some(file => file.name.toLowerCase() === requested.toLowerCase())) {
      files.push({
        name: requested,
        sizeBytes: 0,
        mtime: '',
        kind: requested.startsWith('remote-review-grade-') ? 'codeReview' : 'other',
      });
    }
    files.sort(compareDocuments);
    if (!this.briefFirst()) return files;
    const promptIndex = files.findIndex(file => file.kind === 'prompt');
    if (promptIndex > 0) files.unshift(...files.splice(promptIndex, 1));
    return files;
  });
  readonly onlyPrompt = computed(() => {
    const list = this.artifacts();
    return list.length === 1 && list[0].kind === 'prompt';
  });

  constructor() {
    // Expansion is user-owned UI state. Artifact polling replaces the input
    // array every 10 seconds, so reset only at the task boundary.
    effect(() => {
      this.jobId();
      this.expanded.set(new Set());
      this.editingPrompt.set(false);
      this.fileBodies.reset();
      this.rawVisible.set(new Set());
      this.historyVisible.set(new Set());
      this.initialized.clear();
      this.aspectDocCache.clear();
      this.htmlDocCache.clear();
      this.presentationCache.clear();
    }, { allowSignalWrites: true });

    // Outcome documents open on arrival. Polling may add more, but a document
    // the operator deliberately collapsed stays collapsed.
    effect(() => {
      const nextExpanded = new Set(this.expanded());
      let changed = false;
      for (const file of this.orderedArtifacts()) {
        if (this.initialized.has(file.name)) continue;
        this.initialized.add(file.name);
        if (isResultDocument(file)) {
          nextExpanded.add(file.name);
          changed = true;
        }
      }
      if (changed) this.expanded.set(nextExpanded);
    }, { allowSignalWrites: true });

    // Only visible, expanded documents need their bodies. Prompt body is
    // supplied by the parent; collapsed artifacts load when opened.
    effect(() => {
      const list = this.orderedArtifacts();
      const expanded = this.expanded();
      const jobId = this.jobId();
      const watchPath = this.watchPath() ?? undefined;
      if (!jobId || !this.active()) return;
      for (const file of list) {
        if (file.kind !== 'prompt' && expanded.has(file.name)) {
          this.fileBodies.read(jobId, file.name, watchPath);
        }
      }
    });

    effect(() => {
      const request = this.focusRequest();
      if (!request) return;
      const target = this.orderedArtifacts().find((file) =>
        request.fileName
          ? file.name.toLowerCase() === request.fileName.toLowerCase()
          : file.kind === request.kind);
      if (target) this.focusDocument(target);
    }, { allowSignalWrites: true });
  }

  isExpanded(name: string): boolean {
    return this.expanded().has(name);
  }

  toggleExpanded(name: string): void {
    const next = new Set(this.expanded());
    if (next.has(name)) {
      next.delete(name);
      if (this.isPromptFile(name)) this.editingPrompt.set(false);
    } else {
      next.add(name);
    }
    this.expanded.set(next);
  }

  toggleFromHeader(file: TaskArtifact, event: Event): void {
    const target = event.target as HTMLElement | null;
    if (target?.closest('button, summary, app-document-details-menu')) return;
    if (event instanceof KeyboardEvent && event.key === ' ') event.preventDefault();
    this.toggleExpanded(file.name);
  }

  onDocumentBodyClick(event: MouseEvent): void {
    const anchor = (event.target as HTMLElement | null)?.closest<HTMLAnchorElement>('a[href]');
    const href = anchor?.getAttribute('href')?.split(/[?#]/, 1)[0] ?? '';
    const fileName = href.split('/').pop() ?? '';
    if (!/^(?:aspect-[^/]+\.md|remote-review-(?:grade-)?[^/]+)$/i.test(fileName)) return;
    event.preventDefault();
    this.documentRequested.emit(fileName);
  }
  /** Resolves the body for a file. Prompt comes from the input; others come from the cache. */
  bodyFor(file: TaskArtifact): string | null | undefined {
    if (file.kind === 'prompt') return this.promptContent();
    return this.fileBodies.content().get(file.name);
  }

  presentationFor(file: TaskArtifact): DocumentPresentation {
    const raw = this.bodyFor(file) || '';
    const cached = this.presentationCache.get(file.name);
    if (cached?.raw === raw) return cached.value;
    const value = presentDocument(file, raw, this.aspectDoc(file));
    this.presentationCache.set(file.name, { raw, value });
    return value;
  }

  anchorFor(file: TaskArtifact): string {
    return documentAnchor(file);
  }

  focusDocument(file: TaskArtifact): void {
    if (!this.isExpanded(file.name)) {
      const next = new Set(this.expanded());
      next.add(file.name);
      this.expanded.set(next);
    }
    setTimeout(() => {
      const target = this.host.nativeElement.querySelector<HTMLElement>(`#${documentAnchor(file)}`);
      target?.scrollIntoView({ block: 'start' });
      target?.focus({ preventScroll: true });
    });
  }

  isLoading(name: string): boolean {
    return this.fileBodies.loading().has(name);
  }

  retryFile(name: string): void {
    const jobId = this.jobId();
    if (jobId) this.fileBodies.read(jobId, name, this.watchPath() ?? undefined, true);
  }

  isRawVisible(name: string): boolean {
    return this.rawVisible().has(name);
  }

  isHistoryVisible(name: string): boolean {
    return this.historyVisible().has(name);
  }

  toggleRaw(file: TaskArtifact): void {
    const next = new Set(this.rawVisible());
    if (next.has(file.name)) next.delete(file.name);
    else next.add(file.name);
    this.rawVisible.set(next);
    const nextHistory = new Set(this.historyVisible());
    nextHistory.delete(file.name);
    this.historyVisible.set(nextHistory);
    if (!this.isExpanded(file.name)) this.focusDocument(file);
  }

  toggleHistory(file: TaskArtifact): void {
    const next = new Set(this.historyVisible());
    if (next.has(file.name)) next.delete(file.name);
    else next.add(file.name);
    this.historyVisible.set(next);
    const nextRaw = new Set(this.rawVisible());
    nextRaw.delete(file.name);
    this.rawVisible.set(nextRaw);
    if (!this.isExpanded(file.name)) this.focusDocument(file);
  }

  /** True for a structured `aspect-*.json` artefact (rendered as a card). */
  isAspectJson(file: TaskArtifact): boolean {
    return file.kind === 'aspect' && file.name.toLowerCase().endsWith('.json');
  }

  isHtmlFile(file: TaskArtifact): boolean {
    return /\.html?$/i.test(file.name);
  }

  /**
   * `allow-scripts` powers self-contained interaction in the template iframe.
   * `allow-same-origin` is deliberately omitted so the document receives an
   * opaque origin and cannot inherit Studio's origin or directly read its
   * cookies, storage, or DOM. Network requests still follow normal browser
   * and CORS policy.
   */
  trustedHtmlFor(file: TaskArtifact): SafeHtml | null {
    if (!this.isHtmlFile(file)) return null;
    const raw = this.bodyFor(file);
    if (raw == null) return null;
    const cached = this.htmlDocCache.get(file.name);
    if (cached && cached.raw === raw) return cached.doc;
    const doc = this.sanitizer.bypassSecurityTrustHtml(raw);
    this.htmlDocCache.set(file.name, { raw, doc });
    return doc;
  }

  /**
   * Parsed structured aspect document for an `aspect-*.json` file, or `null`
   * when its body has not loaded yet or is not a valid aspect document (in
   * which case the caller falls back to the markdown renderer). Memoised on
   * the raw body so repeat calls during change detection are cheap.
   */
  aspectDoc(file: TaskArtifact): AspectDocument | null {
    if (!this.isAspectJson(file)) return null;
    const raw = this.bodyFor(file);
    if (raw == null) return null;
    const cached = this.aspectDocCache.get(file.name);
    if (cached && cached.raw === raw) return cached.doc;
    const doc = parseAspectDocument(raw);
    this.aspectDocCache.set(file.name, { raw, doc });
    return doc;
  }

  /** Renders the first ~12 lines of a file's content for the preview block. */
  preview(file: TaskArtifact): string | null {
    const body = this.presentationFor(file).body;
    if (body == null) return null;
    return this.generatePreview(body);
  }

  private generatePreview(content: string): string {
    const lines = content.split(/\r?\n/).slice(0, 12);
    return lines
      .map((l) => (l.length > 120 ? l.slice(0, 117) + '…' : l))
      .join('\n');
  }

  /** Icon of a document kind; a code review shows the letters CR instead. */
  fileIcon(kind: TaskArtifactKind): IconName | null {
    switch (kind) {
      case 'prompt': return 'clipboard-list';
      case 'aspect': return 'search';
      case 'codeReview': return null;
      case 'note':   return 'tag';
      default:       return 'file-text';
    }
  }

  readonly documentBodyTransform = cleanStepResultMarkdown;

  isPromptFile(name: string): boolean {
    return name === 'prompt.md';
  }

  isEditing(): boolean { return this.editingPrompt(); }

  beginEditPrompt(name: string, event: Event): void {
    event.stopPropagation();
    if (this.isRunning()) return;
    if (!this.isExpanded(name)) this.toggleExpanded(name);
    this.editingPrompt.set(true);
  }

  cancelEditPrompt(event: Event): void {
    event.stopPropagation();
    this.editingPrompt.set(false);
  }

  onPromptSave(content: string): void {
    this.save.emit(content);
    this.editingPrompt.set(false);
  }

}
