import { ChangeDetectionStrategy, Component, DestroyRef, computed, effect, inject, input, output, signal, untracked } from '@angular/core';
import { MarkdownViewComponent } from 'coding-agent-chat/markdown';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { Subscription } from 'rxjs';
import { ProjectDocsService } from '../../../../services/project-docs.service';
import { DossierReferenceNavigationService } from '../../../../services/dossier-reference-navigation.service';
import type { ChatActionProposal } from '../../models/orchestrator.model';

/** Where a document stands after its create, read from the later proposals of the same chat. */
export type ChatDocumentDraftState = 'draft' | 'publishing' | 'published';

/**
 * A Draft document a chat `document.create` made, opened inline in the side
 * sheet (CH-8). It shows the page as the Wiki renders Markdown in a
 * scrolling block, opens the
 * document in a Studio tab, adds it to the next message as a context chip,
 * and asks to publish it. Publish does not publish: the host stores a
 * `document.publish` proposal that waits for Approve (decision CH-D3 option A).
 */
@Component({
  selector: 'app-orchestrator-chat-document-draft',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [MarkdownViewComponent, StatusIndicatorComponent],
  templateUrl: './orchestrator-chat-document-draft.component.html',
  styleUrl: './orchestrator-chat-document-draft.component.scss',
})
export class OrchestratorChatDocumentDraftComponent {
  private readonly docs = inject(ProjectDocsService);
  private readonly navigation = inject(DossierReferenceNavigationService);

  /** The executed `document.create` proposal. */
  readonly proposal = input.required<ChatActionProposal>();
  readonly state = input<ChatDocumentDraftState>('draft');
  /** True while the host has a request in flight for this chat. */
  readonly busy = input(false);
  readonly inContext = input(false);
  readonly publish = output<ChatActionProposal>();
  readonly addToContext = output<ChatActionProposal>();

  readonly page = signal<string | null>(null);
  readonly loadFailed = signal(false);

  readonly title = computed(() => {
    const title = this.proposal().args?.['title'];
    return typeof title === 'string' && title.trim() ? title.trim() : (this.proposal().resultKey ?? 'Draft');
  });
  readonly statusLabel = computed(() => {
    switch (this.state()) {
      case 'published': return 'Published';
      case 'publishing': return 'Publish needs approval';
      default: return 'Draft';
    }
  });
  readonly statusTone = computed<StatusTone>(() => this.state() === 'published' ? 'success'
    : this.state() === 'publishing' ? 'warning' : 'info');

  /** Project and page path relative to docs/, joined so the effect compares one string. */
  private readonly pageSource = computed(() =>
    `${this.proposal().project}\n${(this.proposal().resultPath ?? '').replace(/^docs\//i, '')}`);

  private loading: Subscription | null = null;

  constructor() {
    // A transcript refresh hands in a new proposal object; read the page again only when its path changes.
    effect(() => {
      const [project, relPath] = this.pageSource().split('\n');
      untracked(() => this.load(project, relPath));
    });
    inject(DestroyRef).onDestroy(() => this.loading?.unsubscribe());
  }

  openInTab(): void {
    const proposal = this.proposal();
    if (!proposal.resultId) return;
    const published = this.state() === 'published';
    this.navigation.openDossier({
      projectName: proposal.project,
      id: proposal.resultId,
      title: this.title(),
      key: proposal.resultKey && proposal.resultKey !== proposal.resultId ? proposal.resultKey : null,
      entryPath: proposal.resultPath ?? '',
      // The tab reads the document itself; these only label the reference.
      status: published ? 'documented' : 'draft',
      column: published ? null : 'draft',
      phase: null,
      pattern: null,
      valid: true,
    });
  }

  private load(project: string, relPath: string): void {
    this.loading?.unsubscribe();
    this.page.set(null);
    this.loadFailed.set(false);
    if (!relPath) {
      this.loadFailed.set(true);
      return;
    }
    this.loading = this.docs.getWikiFile(project, relPath).subscribe({
      next: file => this.page.set(file.content),
      error: () => this.loadFailed.set(true),
    });
  }
}
