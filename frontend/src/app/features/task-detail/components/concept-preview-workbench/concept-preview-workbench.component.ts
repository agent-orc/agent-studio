import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import type { WorkbenchDocument, WorkbenchPreviewFile } from '../../../../models/project-docs.model';
import { ConceptPreviewSessionStore } from './concept-preview-session.store';
import { ProjectDocsService } from '../../../../services/project-docs.service';
import { ConceptPreviewFrameComponent } from '../concept-preview-frame/concept-preview-frame.component';
import {
  MAX_SESSION_HTML_BYTES, PREVIEW_HEIGHT, conceptPreviews, pickPreview, sessionHtmlPreview, sessionUrlPreview,
  type ConceptPreview,
} from '../concept-preview.model';

type Side = 'left' | 'right';

/**
 * The previews of a concept card on its Concept tab (AGT-5027): the HTML files
 * of the Dossier folder and the document's https links in one frame or two side
 * by side, each with its own selector. The owner can add an HTML file or a URL
 * for this browser session; such entries are never stored.
 */
@Component({
  selector: 'app-concept-preview-workbench',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [ConceptPreviewFrameComponent, DisclosureMarkerComponent, SegmentedControlComponent],
  templateUrl: './concept-preview-workbench.component.html',
  styleUrl: './concept-preview-workbench.component.scss',
})
export class ConceptPreviewWorkbenchComponent {
  private readonly docs = inject(ProjectDocsService);
  private readonly session = inject(ConceptPreviewSessionStore);

  readonly projectName = input.required<string>();
  readonly document = input.required<WorkbenchDocument>();
  /** The card the session entries belong to. */
  readonly cardKey = input.required<string>();

  readonly heightBounds = PREVIEW_HEIGHT;
  readonly files = signal<WorkbenchPreviewFile[]>([]);
  readonly filesState = signal<'loading' | 'ready' | 'error'>('loading');
  readonly compare = signal(false);
  readonly selected = signal<Record<Side, string | null>>({ left: null, right: null });
  readonly height = signal<number>(PREVIEW_HEIGHT.initial);
  readonly maximized = signal<Side | null>(null);

  readonly adding = signal(false);
  readonly addKind = signal<'file' | 'url'>('file');
  readonly addTitle = signal('');
  readonly addUrl = signal('');
  readonly addFile = signal<File | null>(null);
  readonly addError = signal<string | null>(null);

  readonly addKindOptions: readonly SegmentedOption<'file' | 'url'>[] = [
    { value: 'file', label: 'HTML file', testid: 'concept-preview-add-kind-file' },
    { value: 'url', label: 'URL', testid: 'concept-preview-add-kind-url' },
  ];
  readonly modeOptions = computed<readonly SegmentedOption<'single' | 'compare'>[]>(() => [
    { value: 'single', label: 'One frame', testid: 'concept-preview-mode-single' },
    { value: 'compare', label: 'Compare two', testid: 'concept-preview-mode-compare', disabled: this.previews().length === 0 },
  ]);
  readonly workbenchId = computed(() => this.document().workbench.id);
  readonly previews = computed(() => conceptPreviews(this.files(), this.document(),
    this.session.all()[this.cardKey()] ?? []));
  readonly left = computed(() => pickPreview(this.previews(), this.selected().left, 0));
  readonly right = computed(() => pickPreview(this.previews(), this.selected().right, 1));

  private readonly source = computed(() => ({ project: this.projectName(), id: this.workbenchId() }),
    { equal: (a, b) => a.project === b.project && a.id === b.id });

  private readonly load = effect(onCleanup => {
    const { project, id } = this.source();
    this.filesState.set('loading');
    const subscription = this.docs.getWorkbenchPreviews(project, id).subscribe({
      next: list => {
        // The Concept pane opens first on a concept card (AGT-5021); a reply
        // without its list must not take the card page down.
        this.files.set(list?.items ?? []);
        this.filesState.set('ready');
      },
      error: () => {
        this.files.set([]);
        this.filesState.set('error');
      },
    });
    onCleanup(() => subscription.unsubscribe());
  });

  // While a frame is maximized, Esc restores it before any other Esc handler of
  // the detail view sees the key (capture phase on window).
  private readonly escapeRestores = effect(onCleanup => {
    if (!this.maximized()) return;
    const listener = (event: KeyboardEvent) => {
      if (event.key !== 'Escape') return;
      event.preventDefault();
      event.stopPropagation();
      this.restore();
    };
    window.addEventListener('keydown', listener, true);
    onCleanup(() => window.removeEventListener('keydown', listener, true));
  });

  setCompare(compare: boolean): void {
    this.compare.set(compare);
    if (!compare && this.maximized() === 'right') this.maximized.set(null);
  }

  select(side: Side, id: string): void {
    this.selected.update(current => ({ ...current, [side]: id }));
  }

  selectFrom(side: Side, event: Event): void {
    this.select(side, (event.target as HTMLSelectElement).value);
  }

  setHeight(event: Event): void {
    const value = Number((event.target as HTMLInputElement).value);
    if (Number.isFinite(value))
      this.height.set(Math.min(PREVIEW_HEIGHT.max, Math.max(PREVIEW_HEIGHT.min, value)));
  }

  toggleMaximize(side: Side): void {
    this.maximized.update(current => current === side ? null : side);
  }

  restore(): void {
    if (this.maximized()) this.maximized.set(null);
  }

  openAdd(): void {
    this.adding.update(open => !open);
    this.addError.set(null);
  }

  setAddKind(kind: 'file' | 'url'): void {
    this.addKind.set(kind);
    this.addError.set(null);
  }

  text(target: 'title' | 'url', event: Event): void {
    const value = (event.target as HTMLInputElement).value;
    (target === 'title' ? this.addTitle : this.addUrl).set(value);
  }

  pickFile(event: Event): void {
    this.addFile.set((event.target as HTMLInputElement).files?.[0] ?? null);
    this.addError.set(null);
  }

  async submitAdd(event: Event): Promise<void> {
    event.preventDefault();
    this.addError.set(null);
    const sequence = this.session.next();
    let preview: ConceptPreview | null;
    if (this.addKind() === 'url') {
      preview = sessionUrlPreview(sequence, this.addTitle(), this.addUrl());
      if (!preview) {
        this.addError.set('Enter an https: address or a Studio path that starts with /.');
        return;
      }
    } else {
      const file = this.addFile();
      if (!file) {
        this.addError.set('Choose an HTML file.');
        return;
      }
      if (!/\.html?$/i.test(file.name)) {
        this.addError.set('Choose a file that ends in .html or .htm.');
        return;
      }
      if (file.size > MAX_SESSION_HTML_BYTES) {
        this.addError.set('The file is larger than 5 MB.');
        return;
      }
      preview = sessionHtmlPreview(sequence, this.addTitle(), file.name, await file.text());
    }
    this.session.add(this.cardKey(), preview);
    this.select(this.compare() ? 'right' : 'left', preview.id);
    this.addTitle.set('');
    this.addUrl.set('');
    this.addFile.set(null);
    this.adding.set(false);
  }

  removeSession(preview: ConceptPreview): void {
    this.session.remove(this.cardKey(), preview.id);
  }
}
