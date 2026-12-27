import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, ElementRef, HostListener, computed, effect, inject, input, signal, untracked, viewChild } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { DomSanitizer, type SafeHtml } from '@angular/platform-browser';
import { LoadingSurfaceComponent, PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { EmptyStateComponent } from '@studio/ui/components/empty-state/empty-state.component';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { ChatArtifactsService, type ChatArtifactVersion } from '../../../../../services/chat-artifacts.service';
import { ChatComposerHandoffService } from '../../../../../services/chat-composer-handoff.service';
import { buildIsolatedHtmlSrcdoc } from '../../../../../services/sandboxed-html.util';
import { TaskService } from '../../../../../services/task.service';
import { readWorkAppReference } from '../../../../../services/work-app-reference';
import {
  ALL_OWNERS, ARTIFACT_KIND_OPTIONS, artifactEntryPath, artifactKindLabel, artifactOwners, filterArtifacts,
  normalizeDocsFolder, ownerLabel, takeIntoDocsCardArgs, takeIntoDocsProposal, takeIntoDocsTitle,
  type ArtifactKindFilter, type TakeIntoDocsProposal,
} from './wiki-artifacts.model';

/** A longer plain-text error body is a dump, not a message for the person. */
const MAX_PLAIN_ERROR_LENGTH = 200;

/** Outcome of a confirmed "Take into docs" proposal. */
interface TakeIntoDocsResult {
  cardKey: string;
  proposal: TakeIntoDocsProposal;
}

/**
 * AGT-5178: the "Artifacts" source of the Wiki. Lists the chat artifacts of the
 * project's Studio data repository (AGT-5165) with kind, owner, latest version
 * and date; opens a version in the sandboxed frame, where a work app (AGT-5177)
 * hands its references to the chat composer; and turns "Take into docs" into a
 * card proposal that becomes a Backlog card when the person confirms it.
 * Artifacts are never edited here.
 */
@Component({
  selector: 'app-wiki-artifacts',
  imports: [DatePipe, EmptyStateComponent, LoadingSurfaceComponent, PendingButtonDirective, SegmentedControlComponent,
    StatusIndicatorComponent, StudioIconComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './wiki-artifacts.component.html',
  styleUrl: './wiki-artifacts.component.scss',
})
export class WikiArtifactsComponent {
  readonly projectName = input.required<string>();

  private readonly artifacts = inject(ChatArtifactsService);
  private readonly tasks = inject(TaskService);
  private readonly composerHandoff = inject(ChatComposerHandoffService);
  private readonly sanitizer = inject(DomSanitizer);

  readonly kindOptions = ARTIFACT_KIND_OPTIONS;
  readonly kindLabel = artifactKindLabel;
  readonly ownerLabel = ownerLabel;
  readonly allOwners = ALL_OWNERS;

  readonly kind = signal<ArtifactKindFilter>('all');
  readonly owner = signal(ALL_OWNERS);
  readonly query = signal('');
  readonly selectedName = signal<string | null>(null);
  /** The version picked in the viewer; null follows the latest. */
  readonly pickedVersion = signal<number | null>(null);

  readonly list = rxResource({
    params: () => this.projectName(),
    stream: ({ params }) => this.artifacts.list(params),
  });
  readonly items = computed(() => (this.list.hasValue() ? this.list.value().items : []));
  readonly owners = computed(() => artifactOwners(this.items()));
  readonly visible = computed(() =>
    filterArtifacts(this.items(), { kind: this.kind(), owner: this.owner(), query: this.query() }));
  readonly listError = computed(() => this.list.error() ? errorText(this.list.error(), 'Artifacts could not be loaded.') : null);

  readonly selected = computed(() => this.items().find(item => item.name === this.selectedName()) ?? null);
  readonly versionList = rxResource({
    params: () => this.selected() ? { project: this.projectName(), name: this.selected()!.name } : undefined,
    stream: ({ params }) => this.artifacts.versions(params.project, params.name),
  });
  readonly versions = computed(() => (this.versionList.hasValue() ? this.versionList.value().items : []));
  readonly version = computed<ChatArtifactVersion | null>(() => {
    const items = this.versions();
    return items.find(item => item.version === this.pickedVersion()) ?? items[0] ?? null;
  });
  readonly html = rxResource({
    params: () => {
      const version = this.version();
      return version ? { project: this.projectName(), name: version.name, version: version.version } : undefined;
    },
    stream: ({ params }) => this.artifacts.html(params.project, params.name, params.version),
  });
  readonly viewerError = computed(() => {
    const error = this.versionList.error() ?? this.html.error();
    return error ? errorText(error, 'This version could not be loaded.') : null;
  });
  readonly srcdoc = computed<SafeHtml | null>(() => {
    const html = this.html.hasValue() ? this.html.value() : '';
    const version = this.version();
    if (!html || !version) return null;
    return this.sanitizer.bypassSecurityTrustHtml(
      buildIsolatedHtmlSrcdoc(html, { workAppPath: artifactEntryPath(version) }));
  });

  readonly proposal = signal<TakeIntoDocsProposal | null>(null);
  readonly targetFolder = signal('');
  readonly folderError = computed(() =>
    this.proposal() && normalizeDocsFolder(this.targetFolder()) === null ? 'The target folder must stay inside docs/.' : null);
  readonly creating = signal(false);
  readonly createError = signal<string | null>(null);
  readonly result = signal<TakeIntoDocsResult | null>(null);
  readonly proposalTitle = computed(() => {
    const proposal = this.proposal();
    return proposal ? takeIntoDocsTitle(proposal) : '';
  });

  private readonly frame = viewChild<ElementRef<HTMLIFrameElement>>('artifactFrame');
  private readonly viewer = viewChild<ElementRef<HTMLElement>>('viewer');

  constructor() {
    // A proposal belongs to one version; switching the artifact or version drops it.
    effect(() => {
      this.version();
      untracked(() => this.dismissProposal());
    });
  }

  open(name: string): void {
    if (this.selectedName() !== name) this.pickedVersion.set(null);
    this.selectedName.set(name);
    queueMicrotask(() => this.viewer()?.nativeElement.scrollIntoView?.({ block: 'nearest' }));
  }

  pickVersion(value: string): void {
    this.pickedVersion.set(Number(value));
  }

  takeIntoDocs(): void {
    const version = this.version();
    if (!version) return;
    const proposal = takeIntoDocsProposal(version);
    this.result.set(null);
    this.createError.set(null);
    this.proposal.set(proposal);
    this.targetFolder.set(proposal.targetFolder);
  }

  dismissProposal(): void {
    this.proposal.set(null);
    this.createError.set(null);
    this.result.set(null);
  }

  /** The person's confirmation: the proposal becomes a Backlog card through the chat's card.create path (CH-7). */
  createCard(): void {
    const draft = this.proposal();
    const targetFolder = normalizeDocsFolder(this.targetFolder());
    if (!draft || targetFolder === null || this.creating() || this.result()) return;
    const proposal = { ...draft, targetFolder };
    this.creating.set(true);
    this.createError.set(null);
    this.tasks.runChatDirectiveAction(`project:${this.projectName()}`, {
      kind: 'card.create',
      args: takeIntoDocsCardArgs(proposal),
      rationale: `Take into docs from the Wiki artifacts: ${proposal.artifactPath}`,
    }).subscribe({
      next: response => {
        this.creating.set(false);
        const cardKey = response.proposal?.resultKey ?? response.proposal?.resultId ?? '';
        if (response.proposal?.status === 'failed' || !cardKey) {
          this.createError.set(response.proposal?.error || response.error || 'The card was not created.');
          return;
        }
        this.result.set({ cardKey, proposal });
        this.tasks.refresh(true);
      },
      error: error => {
        this.creating.set(false);
        this.createError.set(errorText(error, 'The card was not created.'));
      },
    });
  }

  @HostListener('window:message', ['$event'])
  onFrameMessage(event: MessageEvent): void {
    const frame = this.frame()?.nativeElement;
    if (!frame || event.source !== frame.contentWindow) return;
    const reference = readWorkAppReference(event.data);
    if (reference !== null) this.composerHandoff.deliver(reference);
  }
}

function errorText(error: unknown, fallback: string): string {
  const raw = (error as { error?: unknown } | null)?.error;
  // The HTML of a version is read as text, so its error body arrives as an unparsed string.
  const body = typeof raw === 'string' ? parseJson(raw) : raw;
  if (body && typeof body === 'object') {
    // Artifact routes answer `{ error: code, message }`, chat action routes `{ code, error }`.
    const { message, error: text } = body as { message?: unknown; error?: unknown };
    if (typeof message === 'string' && message.trim()) return message;
    if (typeof text === 'string' && text.trim()) return text;
  }
  if (typeof body === 'string' && body.trim() && body.length < MAX_PLAIN_ERROR_LENGTH && !body.trimStart().startsWith('<')) return body;
  return fallback;
}

/** The parsed JSON, or the text itself when it is not JSON. */
function parseJson(text: string): unknown {
  try {
    return JSON.parse(text);
  } catch {
    return text;
  }
}
