import { NgTemplateOutlet } from '@angular/common';
import { HttpClient, HttpParams } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, OnDestroy, afterRenderEffect, computed, effect, inject, input, signal, untracked, viewChild } from '@angular/core';
import { takeUntilDestroyed, toObservable, toSignal } from '@angular/core/rxjs-interop';
import { MarkdownViewComponent } from 'coding-agent-chat/markdown';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { NotificationService } from '@studio/ui/services/notification.service';
import { catchError, forkJoin, map, of, switchMap, tap } from 'rxjs';
import { DecisionSummaryComponent } from '../../decision-records/decision-summary/decision-summary.component';
import type { DecisionRecord } from '../../decision-records/decision-record';
import { DecisionRecordsService } from '../../../services/decision-records.service';
import { AuthSessionState } from '../../../services/auth.service';
import { copyTextToClipboard } from '../../../services/clipboard.util';
import { TASK_REFERENCE_CHAT_PROVIDER } from '../../../services/task-reference-chat.provider';
import { TaskReferenceNavigationService } from '../../../services/task-reference-navigation.service';
import { DossierCatalogueService } from '../../../services/dossier-catalogue.service';
import { DossierReferenceNavigationService } from '../../../services/dossier-reference-navigation.service';
import { resolveDossierReference } from '../../../services/dossier-reference.util';
import { withProjectHubRoute } from '../../project-detail/route';
import { StudioTabStateService } from '../../studio-shell/services/studio-tab-state.service';
import { magazineHref, teamHref } from '../../studio-shell/services/studio-route';
import type { IssueLocation, MagazineLocation } from '../../studio-shell/studio-shell.types';
import { WeeklyIssueViewComponent } from '../../team-member-team/weekly-issue-view/weekly-issue-view';
import { BatchPanelComponent } from '../../batch-gate/batch-panel/batch-panel';

export interface MagazineAuthor { principal: string; teamMember: string | null; teamMemberId?: string | null; roleId?: string | null }
export interface MagazineSource { kind: string; ref: string }
export interface MagazineSummary { scope: string; slug: string; revision: number; title: string; summary: string; kind: string; authors: MagazineAuthor[]; sources: MagazineSource[]; updatedAt: string; pinned: boolean; leadImportance?: number | null }
export interface MagazineArticle extends MagazineSummary { body: string; currentRevision: number; author: MagazineAuthor; items?: readonly MagazineEditorialItem[] }
interface MagazineEditorialItem {
  id: string;
  headline: string;
  importance: number;
  howDerived: string;
  evidence: readonly string[];
  proposal: string;
  needsOwner: boolean;
}
export interface MagazineHistory { revisions: { revision: number; at: string; author: MagazineAuthor; title: string }[] }
export interface MagazineChild { scope: string; label: string }

@Component({
  selector: 'app-magazine-view', standalone: true,
  imports: [NgTemplateOutlet, MarkdownViewComponent, BatchPanelComponent, LoadingSurfaceComponent, WeeklyIssueViewComponent, DecisionSummaryComponent], providers: [TASK_REFERENCE_CHAT_PROVIDER],
  templateUrl: './magazine-view.html', styleUrl: './magazine-view.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class MagazineViewComponent implements OnDestroy {
  readonly scope = input.required<string>();
  readonly label = input<string>('Magazine');
  readonly slug = input<string>();
  readonly revision = input<number>();
  readonly fromProjectHub = input(false);
  readonly fromIssue = input<IssueLocation>();
  readonly workspaceId = computed(() => this.scope().startsWith('workspace:') ? this.scope().slice('workspace:'.length) : null);
  readonly children = input<readonly MagazineChild[]>([]);
  readonly projects = input<readonly MagazineChild[]>([]);
  private readonly http = inject(HttpClient);
  private readonly destroyRef = inject(DestroyRef);
  private readonly auth = inject(AuthSessionState);
  private readonly reader = computed(() => {
    const status = this.auth.status();
    if (status?.profile === 'local') return 'local';
    return status?.authenticated && status.user ? `user:${status.user.id}` : null;
  });
  private readonly tabs = inject(StudioTabStateService);
  private readonly tasks = inject(TaskReferenceNavigationService);
  private readonly dossier = inject(DossierCatalogueService);
  private readonly dossierNav = inject(DossierReferenceNavigationService);
  private readonly notifications = inject(NotificationService);
  private readonly magazineRoot = viewChild<ElementRef<HTMLElement>>('magazineRoot');
  private readonly articleTitle = viewChild<ElementRef<HTMLElement>>('articleTitle');
  private readonly bodyHost = viewChild<ElementRef<HTMLElement>>('bodyHost');
  private readonly batchPanel = viewChild<BatchPanelComponent>('batchPanel');
  readonly batchTarget = signal<string | null>(null);
  readonly scopeProject = computed(() => this.projects().find(project => project.scope === this.scope()) ?? null);
  readonly closeBatch = () => this.batchTarget.set(null);
  readonly articles = signal<MagazineSummary[]>([]);
  readonly article = signal<MagazineArticle | null>(null);
  private readonly decisionRecords = inject(DecisionRecordsService);
  readonly decisionSources = toSignal(toObservable(this.article).pipe(
    switchMap(article => {
      const ids = [...new Set(article?.sources.filter(source => source.kind === 'decision').map(source => source.ref))];
      return ids.length ? forkJoin(ids.map(id => this.decisionRecords.read(id).pipe(
        map(record => [id, record] as const),
      ))).pipe(map(records => new Map(records))) : of(new Map<string, DecisionRecord | null>());
    }),
  ), { initialValue: new Map<string, DecisionRecord | null>() });
  readonly history = signal<MagazineHistory | null>(null);
  readonly busy = signal(true);
  readonly error = signal(false);
  private readonly revisionSeen = signal(new Map<string, number>());
  private observer: MutationObserver | null = null;
  readonly sortedArticles = computed(() => [...this.articles()].sort((a, b) => Number(b.pinned) - Number(a.pinned) || Date.parse(b.updatedAt) - Date.parse(a.updatedAt)));

  constructor() {
    effect(onCleanup => {
      const scope = this.scope();
      const slug = this.slug();
      const revision = this.revision();
      const reader = this.reader();
      this.article.set(null);
      this.history.set(null);
      this.articles.set([]);
      this.batchTarget.set(null);
      this.busy.set(true);
      this.error.set(false);
      this.revisionSeen.set(new Map());
      if (slug) {
        onCleanup(this.loadArticle(scope, slug, revision));
        return;
      }
      let params = new HttpParams().set('scope', scope);
      if (reader) params = params.set('includeReadState', true);
      const subscription = this.http.get<{ articles: MagazineSummary[]; readState?: Record<string, number> }>('/api/magazine', { params }).subscribe({
        next: result => {
          this.revisionSeen.update(confirmed => {
            const seen = new Map(Object.entries(result.readState ?? {}));
            for (const [slug, revision] of confirmed) {
              seen.set(slug, Math.max(seen.get(slug) ?? 0, revision));
            }
            return seen;
          });
          this.articles.set(result.articles ?? []);
          this.busy.set(false);
        },
        error: () => { this.error.set(true); this.busy.set(false); },
      });
      onCleanup(() => subscription.unsubscribe());
    });
    effect(() => {
      this.observer?.disconnect();
      this.observer = null;
      const article = this.article();
      const host = this.bodyHost()?.nativeElement;
      if (!article || !host) return;
      this.dossier.ensureLoaded().subscribe(() => this.scheduleLinkify());
      this.observer = new MutationObserver(() => this.scheduleLinkify());
      this.observer.observe(host, { childList: true, subtree: true });
      this.scheduleLinkify();
    });
    effect(() => {
      const id = this.batchTarget();
      const panel = this.batchPanel();
      if (id && panel) panel.openBatch(id);
    });
    afterRenderEffect({ write: () => {
      const title = this.articleTitle()?.nativeElement;
      const article = this.article();
      if (!title || !article) return;
      this.magazineRoot()?.nativeElement.scrollIntoView({ block: 'start' });
      title.focus({ preventScroll: true });
      untracked(() => this.acknowledge(article));
    } });
  }

  ngOnDestroy(): void { this.observer?.disconnect(); }
  byline(author: MagazineAuthor): string {
    const role = author.roleId?.replace(/[-_]/g, ' ').replace(/\b\w/g, letter => letter.toUpperCase());
    return [author.teamMember || author.principal, role].filter(Boolean).join(' · ');
  }
  authors(article: MagazineSummary): string { return article.authors.map(author => this.byline(author)).join(', '); }
  relativeTime(at: string): string {
    const minutes = Math.max(0, Math.floor((Date.now() - Date.parse(at)) / 60000));
    if (minutes < 1) return 'just now';
    if (minutes < 60) return `${minutes} minute${minutes === 1 ? '' : 's'} ago`;
    const hours = Math.floor(minutes / 60);
    if (hours < 24) return `${hours} hour${hours === 1 ? '' : 's'} ago`;
    const days = Math.floor(hours / 24);
    return `${days} day${days === 1 ? '' : 's'} ago`;
  }
  marker(article: MagazineSummary): string | null {
    const seen = this.revisionSeen().get(article.slug);
    return seen == null ? 'New' : seen < article.revision ? 'Updated' : null;
  }
  articleLink(location: MagazineLocation): string {
    const fromProjectHub = this.fromProjectHub() && location.scope === this.scope();
    return magazineHref({ ...location, fromIssue: this.fromIssue(), fromProjectHub: fromProjectHub ? true : undefined }, window.location.hash);
  }
  listLink(): string {
    const fromIssue = this.fromIssue();
    if (fromIssue) return teamHref({ kind: 'team', teamMemberId: 'magazine', ...fromIssue }, window.location.hash);
    const scope = this.scope();
    if (this.fromProjectHub() && this.scopeProject()) {
      return withProjectHubRoute(window.location.hash, scope.slice('project:'.length), 'magazine');
    }
    return magazineHref({ scope }, window.location.hash);
  }
  async copyRevisionLink(article: MagazineArticle): Promise<void> {
    const url = new URL(window.location.pathname + magazineHref(article), window.location.origin);
    if (await copyTextToClipboard(url.href)) this.notifications.success('Revision link copied');
    else this.notifications.error('Could not copy the revision link');
  }
  private acknowledge(article: MagazineArticle): void {
    const reader = this.reader();
    if (!reader) return;
    const scope = this.scope();
    const path = `/api/magazine/${encodeURIComponent(article.scope)}/${encodeURIComponent(article.slug)}/read-state`;
    this.http.post<{ revision: number }>(path, { revision: article.revision })
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: ({ revision }) => {
          if (this.scope() !== scope || this.reader() !== reader) return;
          this.revisionSeen.update(seen => new Map(seen).set(article.slug, Math.max(seen.get(article.slug) ?? 0, revision)));
        },
        // Keep the last confirmed state. Reopening the article attempts the acknowledgement again.
        error: () => undefined,
      });
  }

  private loadArticle(scope: string, slug: string, revision?: number): () => void {
    const path = `/api/magazine/${encodeURIComponent(scope)}/${encodeURIComponent(slug)}`;
    const params = revision === undefined ? {} : { params: new HttpParams().set('revision', revision) };
    const subscription = this.http.get<MagazineArticle>(path, params).pipe(
      tap(article => {
        this.article.set(article);
        this.busy.set(false);
      }),
      switchMap(() => this.http.get<MagazineHistory>(`${path}/history`).pipe(catchError(() => of(null)))),
    ).subscribe({
      next: history => this.history.set(history),
      error: () => {
        this.error.set(true);
        this.busy.set(false);
      },
    });
    return () => subscription.unsubscribe();
  }
  openScope(child: MagazineChild): void {
    if (child.scope.startsWith('project:')) {
      this.tabs.open({ kind: 'hub', projectName: child.label, section: 'magazine' });
    } else this.tabs.open({ kind: 'magazine', scope: child.scope, label: child.label });
  }
  sourceLink(source: MagazineSource): boolean {
    if (source.kind === 'card') return this.tasks.openReference(source.ref);
    if (source.kind === 'dossier') {
      const reference = resolveDossierReference(source.ref, this.dossier.index(), this.scopeProject()?.label ?? null);
      if (reference) { this.dossierNav.openDossier(reference); return true; }
    }
    if (source.kind === 'batch' && this.scopeProject()) {
      this.batchTarget.set(source.ref);
      return true;
    }
    return false;
  }
  sourceResolved(source: MagazineSource): boolean {
    if (source.kind === 'card') return this.tasks.markdownReferences().some(ref => ref.label.toUpperCase() === source.ref.toUpperCase());
    if (source.kind === 'dossier') return !!resolveDossierReference(source.ref, this.dossier.index(), this.scopeProject()?.label ?? null);
    return source.kind === 'batch' && this.scopeProject() !== null;
  }
  evidenceSource(evidence: string, sources: readonly MagazineSource[]): MagazineSource | undefined {
    const ref = evidence.trim();
    const cited = sources.find(source => source.ref === ref && this.sourceResolved(source));
    return cited ?? [{ kind: 'card', ref }, { kind: 'dossier', ref }].find(source => this.sourceResolved(source));
  }
  private scheduled = false;
  private scheduleLinkify(): void {
    if (this.scheduled) return;
    this.scheduled = true;
    queueMicrotask(() => { this.scheduled = false; this.linkify(); });
  }
  private linkify(): void {
    const root = this.bodyHost()?.nativeElement;
    if (!root) return;
    const projects = this.projects();
    const names = projects.map(p => p.label).filter(Boolean).sort((a, b) => b.length - a.length);
    const pattern = /(?:\b[A-Z]{2,6}-\d+\b|docs\/[\w./-]+\/|\bbatch-[\w-]+\b)/g;
    const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
    const nodes: Text[] = [];
    while (walker.nextNode()) {
      const node = walker.currentNode as Text;
      if (node.parentElement?.closest('a, code, pre, button, script, style, app-task-reference-microcard, app-dossier-reference-chip')) continue;
      nodes.push(node);
    }
    for (const node of nodes) {
      const source = node.textContent || '';
      const matches: { start: number; end: number; action: () => void }[] = [];
      for (const match of source.matchAll(pattern)) {
        const token = match[0];
        const dossier = resolveDossierReference(token, this.dossier.index(), this.scopeProject()?.label ?? null);
        if (dossier) matches.push({ start: match.index, end: match.index + token.length, action: () => this.dossierNav.openDossier(dossier) });
        else if (this.tasks.markdownReferences().some(ref => ref.label.toUpperCase() === token.toUpperCase())) matches.push({ start: match.index, end: match.index + token.length, action: () => this.tasks.openReference(token) });
        else if (token.startsWith('batch-')) {
          const project = projects.find(p => p.scope === this.scope());
          if (project) matches.push({ start: match.index, end: match.index + token.length, action: () => this.batchTarget.set(token) });
        }
      }
      for (const name of names) {
        let at = source.indexOf(name);
        while (at >= 0) {
          const project = projects.find(p => p.label === name)!;
          matches.push({ start: at, end: at + name.length, action: () => this.tabs.open({ kind: 'hub', projectName: project.label }) });
          at = source.indexOf(name, at + name.length);
        }
      }
      if (!matches.length) continue;
      const fragment = document.createDocumentFragment(); let end = 0;
      for (const match of matches.sort((a, b) => a.start - b.start || b.end - a.end)) {
        if (match.start < end) continue;
        fragment.append(source.slice(end, match.start));
        const link = document.createElement('a'); link.href = '#'; link.textContent = source.slice(match.start, match.end);
        link.addEventListener('click', event => { event.preventDefault(); match.action(); });
        fragment.append(link); end = match.end;
      }
      fragment.append(source.slice(end)); node.replaceWith(fragment);
    }
  }
}
