import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { DatePipe } from '@angular/common';
import { HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, effect, inject, input, signal } from '@angular/core';
import { MarkdownViewComponent } from 'coding-agent-chat/markdown';
import { EMPTY, Observable, Subscription, catchError, expand, map, of, switchMap, timer } from 'rxjs';
import type { ProductStateValue } from '@studio/ui';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/loading-surface/loading-surface.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { ProductStateService } from '../../services/product-state.service';
import { studioProjectSlug } from '../../core/navigation/studio-project-slug.util';
import { ReleaseChangedPathComponent, releaseChangeKindLabel } from './components/release-changed-path/release-changed-path.component';
import {
  cardHref,
  teamMemberHref,
  planDocumentHref,
  planHref,
  readReleaseRoute,
  releasePagesHref,
  type ReleaseRouteTarget,
} from './release-page-links';
import type {
  ProjectChangelogFile,
  ReleaseChangedPath,
  ReleaseChangelogResponse,
  ReleasePageListItem,
  ReleasePagePlan,
  ReleasePageView,
} from './release-pages.model';
import { ReleasePagesService } from './services/release-pages.service';

/** A loaded value or why it is missing. */
type Loaded<T> =
  | { status: 'loading' }
  | { status: 'ready'; value: T }
  | { status: 'error'; message: string };

interface ChangeGroup { kind: string; label: string; items: ReleaseChangedPath[] }

const DOCUMENT_KIND_ORDER = ['current-state', 'guide', 'reference', 'dossier', 'document'];
const INSTRUCTION_KIND_ORDER = ['agent-doc', 'prompt', 'skill', 'rule', 'charter'];
/** How often a page whose release commits are still being compared is read again, and how many times. */
const PENDING_RETRY_MS = 3000;
const PENDING_RETRIES = 20;

/**
 * Release pages (Owner decision E18, AGT-4788): the release list, one
 * release (where it is live, cards by plan, changed documents, instructions
 * and team members), its generated release notes and CHANGELOG section, and the
 * project's CHANGELOG.md. Route: `#/projects/<ID>/releases?version=<v>&view=notes|changelog`.
 */
@Component({
  selector: 'app-release-pages',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [AppTooltipDirective, DatePipe, LoadingSurfaceComponent, MarkdownViewComponent, ReleaseChangedPathComponent, StatusIndicatorComponent],
  templateUrl: './release-pages.component.html',
  styleUrl: './release-pages.component.scss',
})
export class ReleasePagesComponent {
  private readonly releases = inject(ReleasePagesService);
  private readonly productStateReads = inject(ProductStateService);

  readonly projectName = input.required<string>();
  /** Immutable registry id for shareable links; the display-name slug when absent. */
  readonly projectId = input<string | null>(null);

  readonly route = signal<ReleaseRouteTarget>(readReleaseRoute(currentHash()));
  readonly projectRef = computed(() => this.projectId() ?? studioProjectSlug(this.projectName()));

  readonly list = signal<Loaded<ReleasePageListItem[]>>({ status: 'loading' });
  readonly page = signal<Loaded<ReleasePageView>>({ status: 'loading' });
  readonly section = signal<Loaded<ReleaseChangelogResponse>>({ status: 'loading' });
  readonly changelog = signal<Loaded<ProjectChangelogFile>>({ status: 'loading' });
  readonly copied = signal(false);

  readonly listHref = computed(() => releasePagesHref(this.projectRef()));
  readonly changelogHref = computed(() => releasePagesHref(this.projectRef(), { view: 'changelog' }));

  readonly view = computed(() => valueOf(this.page()));
  readonly listItems = computed(() => valueOf(this.list()) ?? []);
  readonly changelogContent = computed(() => valueOf(this.changelog())?.content ?? '');
  readonly sectionMarkdown = computed(() => valueOf(this.section())?.markdown ?? null);
  /** The section as rendered: the marker comment is for the insertion script, not for readers. */
  readonly sectionPreview = computed(() => this.sectionMarkdown()
    ?.split('\n').filter(line => !line.startsWith('<!-- generated-release-section: ')).join('\n') ?? null);
  /** The command that writes the section into CHANGELOG.md, quoted for a POSIX shell. */
  readonly sectionCommand = computed(() => ['scripts/release/changelog-section.sh', '--project', this.projectName(),
    '--version', this.route().version ?? '', '--changelog', 'CHANGELOG.md'].map(shellQuote).join(' '));
  /** Card total of the page: the sum of the cards in its plan groups (R3). */
  readonly cardCount = computed(() => this.view()?.plans.reduce((sum, plan) => sum + plan.cards.length, 0) ?? 0);
  readonly documentGroups = computed(() => groups(this.view()?.changes.documents ?? [], DOCUMENT_KIND_ORDER));
  readonly instructionGroups = computed(() => groups(this.view()?.changes.instructions ?? [], INSTRUCTION_KIND_ORDER));
  readonly productNotes = computed(() => (this.view()?.plans ?? [])
    .map(plan => ({ ...plan, cards: plan.cards.filter(card => !card.maintenance) }))
    .filter(plan => plan.cards.length > 0));
  readonly maintenanceNotes = computed(() => (this.view()?.plans ?? []).flatMap(plan => plan.cards.filter(card => card.maintenance)));
  /** Changed documents and instructions that still exist, newline-joined so an unchanged list reads once. */
  private readonly statePaths = computed(() => {
    const changes = this.view()?.changes;
    if (changes?.state !== 'ready') return '';
    return [...new Set([...changes.documents, ...changes.instructions]
      .filter(change => change.status !== 'removed').map(change => change.path))].join('\n');
  });
  /** AGT-4785 product state of each changed document and instruction, by path (AGT-4817). */
  readonly productStates = signal<ReadonlyMap<string, ProductStateValue>>(new Map());

  constructor() {
    const listener = () => this.route.set(readReleaseRoute(currentHash()));
    window.addEventListener('hashchange', listener);
    window.addEventListener('popstate', listener);
    inject(DestroyRef).onDestroy(() => {
      window.removeEventListener('hashchange', listener);
      window.removeEventListener('popstate', listener);
    });

    effect(onCleanup => {
      const project = this.projectName();
      const { view, version } = this.route();
      this.copied.set(false);
      const subscriptions: Subscription[] = [];
      if (view === 'list') {
        this.list.set({ status: 'loading' });
        subscriptions.push(load(this.releases.list(project), 'The releases', value => this.list.set(value)));
      }
      if ((view === 'release' || view === 'notes') && version) {
        this.page.set({ status: 'loading' });
        subscriptions.push(load(untilCompared(() => this.releases.page(project, version), page => page.changes.state),
          `Release ${version}`, value => this.page.set(value)));
      }
      if (view === 'notes' && version) {
        this.section.set({ status: 'loading' });
        subscriptions.push(load(untilCompared(() => this.releases.changelogSection(project, version),
          section => section.changesState), `The changelog section of ${version}`, value => this.section.set(value)));
      }
      if (view === 'changelog') {
        this.changelog.set({ status: 'loading' });
        subscriptions.push(load(this.releases.changelogFile(project), 'CHANGELOG.md', value => this.changelog.set(value)));
      }
      onCleanup(() => subscriptions.forEach(subscription => subscription.unsubscribe()));
    });

    // One batched product state read per page; a failed read leaves the rows without a badge.
    effect(onCleanup => {
      const project = this.projectName();
      const paths = this.statePaths() ? this.statePaths().split('\n') : [];
      this.productStates.set(new Map());
      if (paths.length === 0) return;
      const subscription = this.productStateReads.read(project, { paths }).pipe(
        catchError(() => of(null)),
      ).subscribe(response => {
        // Entries answer in request order, one per path.
        if (response) this.productStates.set(new Map(paths.flatMap((path, index) =>
          response.paths[index] ? [[path, response.paths[index]] as const] : [])));
      });
      onCleanup(() => subscription.unsubscribe());
    });
  }

  releaseHref(version: string, view: 'release' | 'notes' = 'release'): string {
    return releasePagesHref(this.projectRef(), { version, view });
  }

  cardHref(key: string): string { return cardHref(key); }
  teamMemberHref(id: string): string { return teamMemberHref(id); }
  planHref(plan: ReleasePagePlan): string | null { return planHref(this.projectRef(), plan); }
  planDocumentHref(plan: ReleasePagePlan): string | null { return planDocumentHref(this.projectRef(), plan); }

  productState(path: string): ProductStateValue | null {
    return this.productStates().get(path) ?? null;
  }

  shortSha(sha: string): string { return sha.slice(0, 9); }

  messageOf(loaded: Loaded<unknown>): string {
    return loaded.status === 'error' ? loaded.message : '';
  }

  liveLabel(page: Pick<ReleasePageView, 'liveIn'>): string {
    return page.liveIn.length ? page.liveIn.map(item => item.name).join(', ') : 'Not current in any environment';
  }

  copySection(markdown: string): void {
    void navigator.clipboard?.writeText(markdown).then(() => this.copied.set(true), () => this.copied.set(false));
  }
}

function shellQuote(value: string): string {
  return /^[\w./:@=-]+$/.test(value) ? value : `'${value.replace(/'/g, `'\\''`)}'`;
}

function valueOf<T>(loaded: Loaded<T>): T | null {
  return loaded.status === 'ready' ? loaded.value : null;
}

function currentHash(): string {
  return typeof window === 'undefined' ? '' : window.location.hash;
}

function groups(items: readonly ReleaseChangedPath[], order: readonly string[]): ChangeGroup[] {
  const kinds = [...order, ...[...new Set(items.map(item => item.kind))].filter(kind => !order.includes(kind))];
  return kinds.map(kind => ({ kind, label: releaseChangeKindLabel(kind), items: items.filter(item => item.kind === kind) }))
    .filter(group => group.items.length > 0);
}

/** Reads again while the server still compares the release commits, then completes. */
function untilCompared<T>(read: () => Observable<T>, state: (value: T) => string): Observable<T> {
  return read().pipe(
    expand((value, index) => state(value) === 'pending' && index < PENDING_RETRIES
      ? timer(PENDING_RETRY_MS).pipe(switchMap(() => read()))
      : EMPTY),
  );
}

function load<T>(source: Observable<T>, subject: string, set: (value: Loaded<T>) => void) {
  return source.pipe(
    map(value => ({ status: 'ready', value }) as Loaded<T>),
    catchError((error: unknown) => of({ status: 'error', message: message(error, subject) } as Loaded<T>)),
  ).subscribe(set);
}

function message(error: unknown, subject: string): string {
  if (error instanceof HttpErrorResponse) {
    const body: unknown = error.error;
    const text = body && typeof body === 'object' ? (body as { error?: unknown }).error : null;
    if (typeof text === 'string' && text.trim()) return text;
    if (error.status === 404) return `${subject} could not be found on this server.`;
  }
  return `${subject} could not be loaded. Reload the page to try again.`;
}
