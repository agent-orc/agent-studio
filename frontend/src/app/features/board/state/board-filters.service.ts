import { DestroyRef, Injectable, computed, effect, inject, signal, untracked } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { finalize, type Subscription } from 'rxjs';
import { GroupedJobsResponse, GroupedJobs, TaskInfo, taskDependencyKey } from '../../../models/task.model';
import type { IconName } from '../../../models/icon-name';
import { TaskService } from '../../../services/task.service';
import { shortModelName } from '../../../services/format.util';
import { ClientService } from '../../../services/client.service';
import { TagRegistryStore } from '../../../services/tag-registry.store';
import { WorkspaceScopeService } from '../../../services/workspace-scope.service';
import { projectIdentity } from '../../../services/project-identity.util';
import { kvValueOf, routeSegmentOf, withKvSegment } from '../../../core/navigation/url-hash.util';
import { CardDeploymentService } from '../../deployments/services/card-deployment.service';
import { BoardWindowChanges, mergeBoardWindow, windowIdentities } from './board-window-merge';

export type EnvironmentCardFilter = 'all' | 'staging-only' | 'production' | 'not-production' | 'rolled-back';

/**
 * Cycle 9 board feature service: free-text search query, four faceted
 * filter axes (owner / project / type / tags), the URL-hash + query-param
 * round-trip, and the `filteredGrouped` derivation that the kanban
 * shell binds. Lifted out of `app.ts` per ADR-0034 so the shell stays a
 * thin coordinator and the filter state machine has one grep target.
 *
 * Contracts preserved from the pre-extraction shell:
 *
 *   - `activeProjects`           localStorage `activeProjects` (string[])
 *   - `#filters=owner:..;projects:..;type:..;tags:..`  URL hash
 *   - `?q=..&owner=..&type=..&tag=..`                  URL query
 *   - Tag filter is multi-select with AND semantics.
 *   - Type filter is single-select; the Set wrapper stays for shape
 *     compatibility but never holds more than one entry.
 *
 * The legacy `#filter=type:..,tag:..` hash is still honoured on read so
 * old bookmarks keep working.
 */

export interface ActiveFilterPill {
  kind: 'search' | 'owner' | 'project' | 'type' | 'tag' | 'dependsOn' | 'integration' | 'release' | 'environment';
  kindLabel: string;
  /** Identifier used by the remove handler. */
  value: string;
  /** Visible label shown on the pill. */
  label: string;
  /** Optional CSS colour for the leading swatch (tag colour, project colour). */
  swatch: string | null;
  /** Optional leading icon. */
  icon?: IconName;
}

@Injectable({ providedIn: 'root' })
export class BoardFiltersService {
  private previousRoute = typeof window === 'undefined' ? null : routeSegmentOf(window.location.hash);
  private readonly jobService = inject(TaskService);
  private readonly clientService = inject(ClientService);
  private readonly tagRegistryStore = inject(TagRegistryStore);
  private readonly destroyRef = inject(DestroyRef);
  private readonly deployCards = inject(CardDeploymentService);
  private readonly workspaceScope = inject(WorkspaceScopeService);
  constructor() {
    this.destroyRef.onDestroy(() => this.stopFullBoardRead());
    this.jobService.taskEvents.pipe(takeUntilDestroyed()).subscribe(event => {
      // A live deletion can follow a page refresh before the window effect runs.
      if (event.kind === 'snapshot') this.recordWindowChange();
      // Reconnecting reloads only the page. A failed initial filter read has
      // no held board to refresh when that page arrives.
      if (event.kind === 'reconnected' && this.boardActive() && this.filterLoadFailed()) {
        this.retryFilterMatches();
      }
    });
    if (typeof window === 'undefined') return;
    const syncHashFilters = () => this.readFilterHash();
    window.addEventListener('hashchange', syncHashFilters);
    this.destroyRef.onDestroy(() => window.removeEventListener('hashchange', syncHashFilters));
  }

  // ---------- raw filter state ----------

  readonly searchQuery = signal<string>('');

  readonly activeProjects = signal<Set<string>>(
    new Set(safeParseStringArray(localStorage.getItem('activeProjects')))
  );
  private readonly explicitProjectFilter = signal(false);
  readonly hasExplicitProjectFilter = computed(() =>
    this.explicitProjectFilter() && this.activeProjects().size > 0);

  /** null = no filter; otherwise show only jobs whose ownerClientId matches. */
  readonly activeClientFilter = signal<string | null>(null);

  /**
   * null = no filter; otherwise show only jobs that declare the given stable
   * key in their `references.dependsOn`. Drives the "show tasks depending on X"
   * board filter (F34). Compared case-insensitively against F33 stable keys.
   */
  readonly activeDependsOnFilter = signal<string | null>(null);

  readonly activeTypeFilter = signal<Set<string>>(new Set());
  readonly activeTagFilter = signal<Set<string>>(new Set());
  readonly stalledIntegrationOnly = signal(false);

  /**
   * AGT-2709 "waiting for release": narrows the board to the release gate's two
   * sides - the dependents held back by a missing explicit release
   * (`waitsOn.items[].waitingForRelease`) and the terminal targets whose release
   * they are waiting for. Without it, a pending release is only discoverable by
   * opening each card. Note that a target already in `7-archive` is absent from
   * the board feed by design (ASS-1727); it stays reachable through its
   * dependent's card, which is the surface that carries the inline action.
   */
  readonly waitingForReleaseOnly = signal(false);
  readonly environmentFilter = signal<EnvironmentCardFilter>('all');
  private readonly stalledIntegrationTaskRefs = signal<ReadonlySet<string>>(new Set());

  /** Single-select view of the type filter. Null = no type filter. */
  readonly activeType = computed<string | null>(() => {
    const s = this.activeTypeFilter();
    if (s.size === 0) return null;
    return s.values().next().value as string;
  });

  // ---------- derived banners / counters ----------

  readonly bannerProjects = computed<readonly string[]>(() => [...this.activeProjects()]);

  readonly hasActiveFilters = computed(() =>
    this.activeTypeFilter().size > 0
    || this.activeTagFilter().size > 0
    || !!this.activeClientFilter()
    || !!this.activeDependsOnFilter()
    || this.stalledIntegrationOnly()
    || this.waitingForReleaseOnly()
    || this.environmentFilter() !== 'all');

  readonly hasActiveFiltersOrSearch = computed(() =>
    this.searchQuery().trim().length > 0
    || this.activeClientFilter() !== null
    || this.activeDependsOnFilter() !== null
    || this.activeType() !== null
    || this.activeTagFilter().size > 0
    || this.stalledIntegrationOnly()
    || this.waitingForReleaseOnly()
    || this.environmentFilter() !== 'all');

  readonly activeFilterCount = computed(() => {
    let n = 0;
    if (this.searchQuery().trim().length > 0) n += 1;
    if (this.activeClientFilter()) n += 1;
    if (this.activeDependsOnFilter()) n += 1;
    if (this.activeType()) n += 1;
    n += this.activeTagFilter().size;
    if (this.stalledIntegrationOnly()) n += 1;
    if (this.waitingForReleaseOnly()) n += 1;
    if (this.environmentFilter() !== 'all') n += 1;
    return n;
  });

  // ---------- filtered grouped feed ----------

  readonly boardActive = signal(false);
  /**
   * AGT-5115: without a project scope the board shows the projects of the
   * header's workspace; null when All workspaces is chosen.
   */
  private readonly workspaceProjects = computed(() =>
    this.activeProjects().size > 0 ? null : this.workspaceScope.projectNames());
  /** Names of the projects the board shows: the project filter, else the chosen workspace; null without a limit. */
  readonly shownProjects = computed<ReadonlySet<string> | null>(() =>
    this.activeProjects().size > 0 ? this.activeProjects() : this.workspaceProjects());
  readonly hasBoardFilter = computed(() =>
    this.activeProjects().size > 0 || this.workspaceProjects() !== null || this.hasActiveFiltersOrSearch());
  /**
   * AGT-5129: every input that changes which cards the board filter shows.
   * The full board is read again when this key changes, not on each board
   * snapshot; a snapshot is merged into the held full board instead.
   */
  private readonly filterKey = computed(() => JSON.stringify([
    this.searchQuery().trim(),
    this.activeClientFilter(),
    this.activeDependsOnFilter(),
    this.activeType(),
    [...this.activeTagFilter()].sort(),
    this.stalledIntegrationOnly(),
    this.waitingForReleaseOnly(),
    this.environmentFilter(),
    [...this.activeProjects()].sort(),
    sortedOrNull(this.workspaceProjects()),
  ]));
  private readonly needsFullBoard = computed(() =>
    this.hasBoardFilter() && this.hasHiddenCards(this.jobService.grouped()));
  private readonly heldBoard = signal<{ key: string; board: GroupedJobs } | null>(null);
  private readonly fullBoard = computed(() => this.heldBoard()?.board ?? null);
  /** True only while no full board is held for the current filter key. */
  readonly loadingFilterMatches = signal(false);
  /** True only when the first full read of the current filter key failed. */
  readonly filterLoadFailed = signal(false);
  private readonly filterRetry = signal(0);
  private fullBoardRequest: Subscription | null = null;
  private fullBoardRefresh: ReturnType<typeof setTimeout> | null = null;
  private lastFullBoardReadAt = 0;
  private previousWindow: GroupedJobs | null = null;
  private pendingChanges: BoardWindowChanges | null = null;

  private recordWindowChange(): void {
    this.pendingChanges?.observe(this.jobService.grouped(), this.jobService.boardWindow().laneReferences);
  }

  private readonly loadFilterMatches = effect(() => {
    this.filterRetry();
    const key = this.filterKey();
    const needed = this.needsFullBoard();
    const active = this.boardActive();
    const wholeBoard = this.jobService.wholeBoard();
    untracked(() => {
      this.stopFullBoardRead();
      if (!needed) {
        // The first read already brought every card (AGT-5641): hold it, so the
        // paged snapshot that follows does not ask for the board again.
        const whole = this.hasBoardFilter() && wholeBoard;
        if (whole) this.lastFullBoardReadAt = Date.now();
        this.heldBoard.set(whole ? { key, board: this.jobService.grouped() } : null);
        this.loadingFilterMatches.set(false);
        this.filterLoadFailed.set(false);
        return;
      }
      if (!active) {
        this.loadingFilterMatches.set(false);
        return;
      }
      if (this.heldBoard()?.key === key) this.scheduleFullBoardRefresh();
      else this.readFullBoard(key);
    });
  });

  private readonly mergeWindowIntoFullBoard = effect(() => {
    const window = this.jobService.grouped();
    untracked(() => {
      const previous = this.previousWindow;
      const whole = this.jobService.wholeBoard();
      // A whole board is no page: a card the next page leaves out is not gone.
      this.previousWindow = whole ? null : window;
      this.recordWindowChange();
      const held = this.heldBoard();
      if (!held) return;
      if (whole) {
        this.heldBoard.set({ key: held.key, board: window });
        return;
      }
      const previousIds = previous ? windowIdentities(previous) : new Set<string>();
      this.heldBoard.set({ key: held.key, board: mergeBoardWindow(held.board, window, previousIds) });
      if (this.boardActive() && this.needsFullBoard()) this.scheduleFullBoardRefresh();
    });
  });

  retryFilterMatches(): void {
    this.filterRetry.update(value => value + 1);
  }

  /**
   * Reads the full board; only a read without a held board for `key` shows
   * the loading line. A board held for an earlier key stays on screen, since
   * the filter runs on the client.
   */
  private readFullBoard(key: string): void {
    const first = this.heldBoard()?.key !== key;
    if (first) this.loadingFilterMatches.set(true);
    this.filterLoadFailed.set(false);
    this.lastFullBoardReadAt = Date.now();
    const changes = new BoardWindowChanges(this.jobService.grouped(), this.jobService.boardWindow().laneReferences);
    this.pendingChanges = changes;
    const request = this.jobService.getFullBoard().pipe(
      finalize(() => { this.pendingChanges = null; }),
    ).subscribe({
      next: full => {
        this.fullBoardRequest = null;
        this.recordWindowChange();
        const current = this.jobService.grouped();
        // A queued effect must not replay the same displacement as a deletion.
        this.previousWindow = this.jobService.wholeBoard() ? null : current;
        this.heldBoard.set({ key, board: mergeBoardWindow(full, current, changes.removed) });
        this.loadingFilterMatches.set(false);
      },
      error: () => {
        this.fullBoardRequest = null;
        this.loadingFilterMatches.set(false);
        // A failed refresh keeps the held board and shows nothing.
        if (first) this.filterLoadFailed.set(true);
      },
    });
    // A read that already finished must not block the next refresh.
    if (!request.closed) this.fullBoardRequest = request;
  }

  /** Trailing refresh of the held full board, at most once per FULL_BOARD_REFRESH_MS. */
  private scheduleFullBoardRefresh(): void {
    if (this.fullBoardRequest || this.fullBoardRefresh !== null) return;
    const delay = Math.max(0, this.lastFullBoardReadAt + FULL_BOARD_REFRESH_MS - Date.now());
    this.fullBoardRefresh = setTimeout(() => {
      this.fullBoardRefresh = null;
      const held = this.heldBoard();
      if (held && held.key === this.filterKey() && this.boardActive() && this.needsFullBoard()) {
        this.readFullBoard(held.key);
      }
    }, delay);
  }

  private stopFullBoardRead(): void {
    this.fullBoardRequest?.unsubscribe();
    this.fullBoardRequest = null;
    if (this.fullBoardRefresh !== null) clearTimeout(this.fullBoardRefresh);
    this.fullBoardRefresh = null;
  }

  private hasHiddenCards(grouped: GroupedJobs): boolean {
    const totals = this.jobService.boardWindow().laneTotals;
    return (Object.keys(grouped) as (keyof GroupedJobs)[]).some(lane => (totals?.[lane] ?? 0) > grouped[lane].length);
  }

  readonly filteredGrouped = computed(() =>
    this.filterGrouped((this.hasBoardFilter() ? this.fullBoard() : null) ?? this.jobService.grouped(), this.activeProjects()),
  );

  /**
   * Apply the non-project filters plus an explicit project scope. This is used
   * by project-owned pages such as Backlog where stale URL/localStorage project
   * filters must not override the currently selected project.
   */
  filteredGroupedForProject(projectName: string | null): GroupedJobs {
    const active = projectName ? new Set([projectName]) : new Set<string>();
    return this.filterGrouped(this.jobService.grouped(), active);
  }

  private filterGrouped(grouped: GroupedJobs, active: ReadonlySet<string>): GroupedJobs {
    const ownerId = this.activeClientFilter();
    const dependsOnKey = (this.activeDependsOnFilter() ?? '').trim().toUpperCase();
    const types = this.activeTypeFilter();
    const tagIds = this.activeTagFilter();
    const stalledIntegrationOnly = this.stalledIntegrationOnly();
    const stalledIntegrationTaskRefs = this.stalledIntegrationTaskRefs();
    const waitingForReleaseOnly = this.waitingForReleaseOnly();
    const environmentFilter = this.environmentFilter();
    // The targets are derived from the dependents' server-computed waitsOn
    // overlay, so the facet needs one pass over the unfiltered feed before the
    // per-card predicate runs. Only paid for while the facet is on.
    const pendingReleaseTargets = waitingForReleaseOnly
      ? collectPendingReleaseTargets(grouped)
      : EMPTY_TASK_REFS;
    const query = this.searchQuery().trim().toLowerCase();
    const workspace = active.size === 0 ? this.workspaceScope.projectNames() : null;
    const noFilters = active.size === 0 && !workspace && !ownerId && !dependsOnKey && types.size === 0
      && tagIds.size === 0 && !stalledIntegrationOnly && !waitingForReleaseOnly
      && environmentFilter === 'all' && !query;
    if (noFilters) return grouped;
    const matchesQuery = (j: TaskInfo) => {
      if (!query) return true;
      const haystack = [
        j.title, j.id, j.key, j.displayKey, j.projectName, j.agent,
        j.model ?? '', j.cliType ?? '', j.sessionName ?? '', j.state,
        j.ownerClientId ?? '', j.phase ?? '', j.taskType ?? '',
        ...(j.tags ?? []),
      ].join(' ').toLowerCase();
      if (haystack.includes(query)) return true;
      const models = [j.quotaFallback?.model, j.execution?.model, j.model,
        this.clientService.resolve(j.ownerClientId)?.defaultModel];
      return models.some(model => model && (
        model.toLowerCase().includes(query) || shortModelName(model).toLowerCase().includes(query)
      ));
    };
    const filterJobs = (jobs: TaskInfo[]) => jobs.filter(j => {
      if (active.size > 0 && !active.has(j.projectName)) return false;
      if (workspace && !workspace.has(j.projectName)) return false;
      if (ownerId && j.ownerClientId !== ownerId) return false;
      if (dependsOnKey) {
        const refs = j.references;
        const keys = refs?.dependsOnKeys ?? refs?.dependsOn.map(taskDependencyKey) ?? [];
        if (!keys.some(key => key.trim().toUpperCase() === dependsOnKey)) return false;
      }
      if (types.size > 0) {
        const t = j.taskType || 'chore';
        if (!types.has(t)) return false;
      }
      if (tagIds.size > 0) {
        const jobTags = new Set(j.tags ?? []);
        for (const tid of tagIds) if (!jobTags.has(tid)) return false;
      }
      if (stalledIntegrationOnly
          && !stalledIntegrationTaskRefs.has(integrationAlertTaskRef(j.projectName, j.id))) return false;
      if (waitingForReleaseOnly && !isWaitingForRelease(j)
          && !pendingReleaseTargets.has(releaseTargetRef(j.key))) return false;
      if (environmentFilter !== 'all') {
        if (!this.deployCards.badges(j).length) return false;
        const staging = this.deployCards.inEnvironment(j, 'staging');
        const production = this.deployCards.inEnvironment(j, 'production');
        if (environmentFilter === 'staging-only' && (!staging || production)) return false;
        if (environmentFilter === 'production' && !production) return false;
        if (environmentFilter === 'not-production' && production) return false;
        if (environmentFilter === 'rolled-back'
          && !this.deployCards.badges(j).some(badge => badge.state === 'rolled-back')) return false;
      }
      if (!matchesQuery(j)) return false;
      return true;
    });
    const autoReviewFiltered = filterJobs(grouped.autoReview ?? grouped.review);
    return {
      backlog: filterJobs(grouped.backlog ?? []),
      preparation: filterJobs(grouped.preparation),
      orchestratorPrep: filterJobs(grouped.orchestratorPrep ?? []),
      ready: filterJobs(grouped.ready),
      progress: filterJobs(grouped.progress),
      failedPickup: filterJobs(grouped.failedPickup ?? []),
      codeNotComplete: filterJobs(grouped.codeNotComplete ?? []),
      autoReview: autoReviewFiltered,
      humanReview: filterJobs(grouped.humanReview ?? []),
      escalated: filterJobs(grouped.escalated ?? []),
      review: autoReviewFiltered,
      completed: filterJobs(grouped.completed),
      archive: filterJobs(grouped.archive ?? []),
    } as GroupedJobs;
  }

  readonly filteredTaskCount = computed(() => this.hasBoardFilter()
    ? countTasks(this.filteredGrouped()) : this.totalTaskCount());

  readonly totalTaskCount = computed(() =>
    countTasks(this.jobService.grouped(), this.jobService.boardWindow().laneTotals),
  );

  // ---------- pill summary for the strip below the header ----------

  readonly activeFilterPills = computed<ActiveFilterPill[]>(() => {
    const pills: ActiveFilterPill[] = [];
    const query = this.searchQuery().trim();
    if (query) {
      pills.push({
        kind: 'search', kindLabel: 'Search', value: query,
        label: `Search: ${query}`,
        swatch: null,
      });
    }
    const owner = this.activeClientFilter();
    if (owner) {
      const c = this.clientService.resolve(owner);
      pills.push({
        kind: 'owner', kindLabel: 'Owner', value: owner,
        label: `Owner: ${c.displayName || owner}`,
        swatch: c.colour || null,
      });
    }
    const dependsOn = this.activeDependsOnFilter();
    if (dependsOn) {
      pills.push({
        kind: 'dependsOn', kindLabel: 'Depends on', value: dependsOn,
        label: `Depends on: ${dependsOn}`,
        swatch: null,
      });
    }
    if (this.hasExplicitProjectFilter()) {
      for (const name of this.activeProjects()) {
        const id = projectIdentity(name);
        pills.push({
          kind: 'project', kindLabel: 'Project', value: name,
          label: `projects:${name}`, swatch: id.color,
        });
      }
    }
    const t = this.activeType();
    if (t) {
      pills.push({
        kind: 'type', kindLabel: 'Type', value: t,
        label: `Type: ${typeFilterLabel(t)}`,
        swatch: null,
        icon: TYPE_FILTER_ICONS[t],
      });
    }
    const byId = this.tagRegistryStore.byId();
    for (const id of this.activeTagFilter()) {
      const entry = byId.get(id);
      pills.push({
        kind: 'tag', kindLabel: 'Tag', value: id,
        label: `Tag: ${entry?.label ?? id}`,
        swatch: entry?.color ?? null,
      });
    }
    if (this.stalledIntegrationOnly()) {
      pills.push({
        kind: 'integration', kindLabel: 'Integration', value: 'stalled',
        label: 'integration:stalled', swatch: null,
      });
    }
    if (this.waitingForReleaseOnly()) {
      pills.push({
        kind: 'release', kindLabel: 'Release', value: 'waiting',
        label: 'Waiting for release', swatch: null,
      });
    }
    if (this.environmentFilter() !== 'all') {
      const labels: Record<Exclude<EnvironmentCardFilter, 'all'>, string> = {
        'staging-only': 'In Staging, not Production',
        production: 'In Production',
        'not-production': 'Not yet in Production',
        'rolled-back': 'Rolled back',
      };
      const value = this.environmentFilter() as Exclude<EnvironmentCardFilter, 'all'>;
      pills.push({ kind: 'environment', kindLabel: 'Environment', value, label: labels[value], swatch: null });
    }
    return pills;
  });

  removeFilterPill(pill: ActiveFilterPill): void {
    switch (pill.kind) {
      case 'search':
        this.clearSearch();
        break;
      case 'owner':
        this.setClientFilter(null);
        break;
      case 'dependsOn':
        this.setDependsOnFilter(null);
        break;
      case 'project':
        this.toggleProject(pill.value);
        break;
      case 'type':
        this.onSetType(null);
        break;
      case 'tag':
        this.toggleTagFilter(pill.value);
        break;
      case 'integration':
        this.stalledIntegrationOnly.set(false);
        this.writeFilterHash();
        break;
      case 'release':
        this.setWaitingForReleaseOnly(false);
        break;
      case 'environment':
        this.setEnvironmentFilter('all');
        break;
    }
  }

  // ---------- mutators ----------

  setSearchQuery(value: string): void {
    this.searchQuery.set(value);
    this.writeFiltersToQueryParams();
  }

  clearSearch(): void {
    this.searchQuery.set('');
    this.writeFiltersToQueryParams();
  }

  setClientFilter(id: string | null): void {
    this.activeClientFilter.set(id || null);
    this.writeFilterHash();
  }

  /** Show only tasks that depend on `key` (F33 stable key), or clear with null. */
  setDependsOnFilter(key: string | null): void {
    this.activeDependsOnFilter.set(key ? key.trim() : null);
    this.writeFilterHash();
  }

  /** Narrow the board to the release gate's two sides, or clear the facet. */
  setWaitingForReleaseOnly(value: boolean): void {
    this.waitingForReleaseOnly.set(value);
    this.writeFilterHash();
  }

  setEnvironmentFilter(value: EnvironmentCardFilter): void {
    this.environmentFilter.set(value);
    if (value !== 'all') this.deployCards.observe();
    this.writeFilterHash();
  }

  toggleWaitingForReleaseOnly(): void {
    this.setWaitingForReleaseOnly(!this.waitingForReleaseOnly());
  }

  /** Toggle the dependents filter for `key`: re-selecting the active key clears it. */
  toggleDependsOnFilter(key: string): void {
    const trimmed = key.trim();
    const current = this.activeDependsOnFilter();
    this.setDependsOnFilter(
      current && current.toUpperCase() === trimmed.toUpperCase() ? null : trimmed,
    );
  }

  /** Read the new value out of the (change) event so the template stays terse. */
  clientFilterChange(event: Event): string | null {
    const target = event.target as HTMLSelectElement | null;
    const v = target?.value ?? '';
    return v ? v : null;
  }

  clearTypeFilters(): void {
    this.activeTypeFilter.set(new Set());
    this.writeFilterHash();
  }

  /** Single-select set of the type filter (called from the dropdown). */
  onSetType(type: string | null): void {
    this.activeTypeFilter.set(type ? new Set([type]) : new Set());
    this.writeFilterHash();
  }

  toggleTypeFilter(type: string): void {
    const current = this.activeType();
    this.onSetType(current === type ? null : type);
  }

  toggleTagFilter(id: string): void {
    const next = new Set(this.activeTagFilter());
    if (next.has(id)) next.delete(id); else next.add(id);
    this.commitTagFilter(next);
    this.writeFilterHash();
  }

  setTagSelection(ids: ReadonlySet<string>): void {
    this.commitTagFilter(ids);
    this.writeFilterHash();
  }

  /**
   * The only writer of the tag filter. The selection is shared by board,
   * list, Dossier list and wiki, so every change is persisted where the next
   * route without a filters= segment restores it from.
   */
  private commitTagFilter(ids: Iterable<string>): void {
    const next = new Set(ids);
    this.activeTagFilter.set(next);
    localStorage.setItem(SHARED_TAG_FILTERS_KEY, JSON.stringify([...next]));
  }

  toggleProject(name: string): void {
    const current = new Set(this.activeProjects());
    if (current.has(name)) current.delete(name); else current.add(name);
    this.activeProjects.set(current);
    this.explicitProjectFilter.set(current.size > 0);
    localStorage.setItem('activeProjects', JSON.stringify([...current]));
    this.writeFilterHash();
  }

  /**
   * Idempotent single-project set. Used by reactive tab-sync effects where
   * repeated invocations with the same name must not toggle the filter off.
   */
  setSoleProject(name: string): void {
    this.explicitProjectFilter.set(false);
    const current = this.activeProjects();
    if (current.size === 1 && current.has(name)) {
      this.writeFilterHash();
      return;
    }
    this.activeProjects.set(new Set([name]));
    localStorage.setItem('activeProjects', JSON.stringify([name]));
    this.writeFilterHash();
  }

  /**
   * Idempotently narrow a shareable filter URL to one project. Unlike
   * setSoleProject(), this scope is user-selected and therefore remains in the
   * filters=projects:... segment for reloads and shared links.
   */
  setExplicitSoleProject(name: string): void {
    this.activeProjects.set(new Set([name]));
    this.explicitProjectFilter.set(true);
    localStorage.setItem('activeProjects', JSON.stringify([name]));
    this.writeFilterHash();
  }

  /** Clear only the project scope while preserving every other board filter. */
  clearProjectScope(): void {
    this.explicitProjectFilter.set(false);
    if (this.activeProjects().size === 0) return;
    this.activeProjects.set(new Set());
    localStorage.setItem('activeProjects', '[]');
    this.writeFilterHash();
  }

  /**
   * Single-select project switch. Clicking an inactive project chip with
   * no modifier replaces the active set with just that project, so the
   * board, lane counters, and chip strips switch cleanly between projects
   * instead of stacking filters. Clicking the only-active chip clears the
   * filter (back to "all projects"). For additive multi-select callers
   * pass `additive = true` (Ctrl/Cmd+click); that delegates to the legacy
   * toggle behaviour so power users can still compare two boards.
   */
  selectProject(name: string, additive: boolean): void {
    if (additive) {
      this.toggleProject(name);
      return;
    }
    const current = this.activeProjects();
    const isSoleActive = current.size === 1 && current.has(name);
    const next = isSoleActive ? new Set<string>() : new Set<string>([name]);
    this.activeProjects.set(next);
    this.explicitProjectFilter.set(next.size > 0);
    localStorage.setItem('activeProjects', JSON.stringify([...next]));
    this.writeFilterHash();
  }

  isProjectActive(name: string): boolean {
    return this.activeProjects().has(name);
  }

  clearAllFilters(): void {
    this.activeTypeFilter.set(new Set());
    this.commitTagFilter([]);
    this.activeClientFilter.set(null);
    this.activeDependsOnFilter.set(null);
    this.stalledIntegrationOnly.set(false);
    this.waitingForReleaseOnly.set(false);
    this.environmentFilter.set('all');
    this.activeProjects.set(new Set());
    this.explicitProjectFilter.set(false);
    localStorage.setItem('activeProjects', '[]');
    this.writeFilterHash();
  }

  updateAcceptedIntegrationAlertItems(
    items: readonly { taskId: string; projectName: string }[],
  ): void {
    this.stalledIntegrationTaskRefs.set(new Set(
      items.map(item => integrationAlertTaskRef(item.projectName, item.taskId)),
    ));
  }

  /**
   * Clears the search query in addition to all filters. Wired to the
   * sidesheet's "Clear all" affordance — the on-board "Clear all"
   * button only resets faceted filters, not the search box.
   */
  clearSearchAndFilters(): void {
    this.searchQuery.set('');
    this.clearAllFilters();
  }

  /**
   * Drop project names from the active filter that no longer exist in the
   * registry. Called once after watch-path data arrives so stale
   * localStorage values from before a registry rename don't leave the
   * board empty.
   */
  purgeStaleProjects(validNames: ReadonlySet<string>): void {
    const current = this.activeProjects();
    if (current.size === 0) return;
    const cleaned = new Set([...current].filter(n => validNames.has(n)));
    if (cleaned.size !== current.size) {
      this.activeProjects.set(cleaned);
      this.explicitProjectFilter.set(this.explicitProjectFilter() && cleaned.size > 0);
      localStorage.setItem('activeProjects', JSON.stringify([...cleaned]));
      this.writeFilterHash();
    }
  }

  // ---------- URL sync ----------

  /**
   * Hydrate from URL hash + query params. Call once on app boot before
   * the board renders so a bookmark or copy-pasted address lands on
   * the same view.
   */
  hydrateFromUrl(): void {
    this.readFilterHash();
    this.readFiltersFromQueryParams();
  }

  private readFilterHash(): void {
    const hash = window.location.hash || '';
    const route = routeSegmentOf(hash);
    const fromBoard = this.previousRoute === '/board' || this.previousRoute?.startsWith('/projects/') && this.previousRoute.endsWith('/board');
    this.previousRoute = route;
    // The route is authoritative. A board URL without a filters= segment is
    // the unfiltered board, so a hash navigation must not leave the previous
    // in-memory facets stuck on screen. Project-scoped board tabs restore
    // their own scope after route hydration through the shell tab effect.
    this.activeClientFilter.set(null);
    this.activeDependsOnFilter.set(null);
    this.activeProjects.set(new Set());
    this.explicitProjectFilter.set(false);
    localStorage.setItem('activeProjects', '[]');
    this.activeTypeFilter.set(new Set());
    this.stalledIntegrationOnly.set(false);
    this.waitingForReleaseOnly.set(false);
    this.environmentFilter.set('all');

    const rawFilters = kvValueOf(hash, 'filters');
    if (rawFilters != null) {
      const decoded = decodeURIComponent(rawFilters);
      const parts = decoded.split(';').map(p => p.trim()).filter(Boolean);
      let owner: string | null = null;
      let dependsOn: string | null = null;
      const projects = new Set<string>();
      const types = new Set<string>();
      const tags = new Set<string>();
      let stalledIntegrationOnly = false;
      let waitingForReleaseOnly = false;
      let environmentFilter: EnvironmentCardFilter = 'all';
      for (const p of parts) {
        const idx = p.indexOf(':');
        if (idx <= 0) continue;
        const k = p.slice(0, idx).trim();
        const v = p.slice(idx + 1).trim();
        if (!v) continue;
        if (k === 'owner') owner = v;
        else if (k === 'dependsOn') dependsOn = v;
        else if (k === 'projects') v.split(',').filter(Boolean).forEach(x => projects.add(x));
        else if (k === 'type') types.add(v);
        else if (k === 'tags') v.split(',').filter(Boolean).forEach(x => tags.add(x));
        else if (k === 'integration' && v === 'stalled') stalledIntegrationOnly = true;
        else if (k === 'release' && v === 'waiting') waitingForReleaseOnly = true;
        else if (k === 'environment' && ['staging-only', 'production', 'not-production', 'rolled-back'].includes(v))
          environmentFilter = v as EnvironmentCardFilter;
      }
      this.activeClientFilter.set(owner);
      this.activeDependsOnFilter.set(dependsOn);
      this.activeProjects.set(projects);
      this.explicitProjectFilter.set(projects.size > 0);
      localStorage.setItem('activeProjects', JSON.stringify([...projects]));
      const oneType = types.size > 0 ? new Set([types.values().next().value as string]) : new Set<string>();
      this.activeTypeFilter.set(oneType);
      this.commitTagFilter(tags);
      this.stalledIntegrationOnly.set(stalledIntegrationOnly);
      this.waitingForReleaseOnly.set(waitingForReleaseOnly);
      this.environmentFilter.set(environmentFilter);
      if (environmentFilter !== 'all') this.deployCards.observe();
      return;
    }
    const rawLegacy = kvValueOf(hash, 'filter');
    if (rawLegacy != null) {
      const parts = decodeURIComponent(rawLegacy).split(',').map(p => p.trim()).filter(Boolean);
      const types = new Set<string>();
      const tags = new Set<string>();
      for (const p of parts) {
        const [k, v] = p.split(':');
        if (!k || !v) continue;
        if (k === 'type') types.add(v);
        else if (k === 'tag') tags.add(v);
      }
      const oneType = types.size > 0 ? new Set([types.values().next().value as string]) : new Set<string>();
      this.activeTypeFilter.set(oneType);
      this.commitTagFilter(tags);
      return;
    }
    // Area and facet choices belong to the whole work surface: a route
    // without a filter segment restores the shared selection, except an
    // unfiltered board-to-board URL, which stays authoritative for clearing.
    const boardToBoard = fromBoard && route === '/board';
    this.commitTagFilter(boardToBoard
      ? []
      : safeParseStringArray(localStorage.getItem(SHARED_TAG_FILTERS_KEY)));
  }

  private writeFilterHash(): void {
    const segments: string[] = [];
    const owner = this.activeClientFilter();
    if (owner) segments.push(`owner:${owner}`);
    const dependsOn = this.activeDependsOnFilter();
    if (dependsOn) segments.push(`dependsOn:${dependsOn}`);
    const projects = this.hasExplicitProjectFilter() ? [...this.activeProjects()] : [];
    if (projects.length > 0) segments.push(`projects:${projects.join(',')}`);
    const t = this.activeType();
    if (t) segments.push(`type:${t}`);
    const tags = [...this.activeTagFilter()];
    if (tags.length > 0) segments.push(`tags:${tags.join(',')}`);
    if (this.stalledIntegrationOnly()) segments.push('integration:stalled');
    if (this.waitingForReleaseOnly()) segments.push('release:waiting');
    if (this.environmentFilter() !== 'all') segments.push(`environment:${this.environmentFilter()}`);
    // Segment-aware upsert: the route segment of an open overlay (workspace
    // settings, project shell) and legacy segments survive; only the
    // filters= segment is owned here. See url-hash.util.ts for the contract.
    const value = segments.length > 0 ? encodeURIComponent(segments.join(';')) : null;
    const target = withKvSegment(window.location.hash || '', 'filters', value, ['filter']);
    if (target !== window.location.hash) {
      history.replaceState(null, '', window.location.pathname + window.location.search + target);
    }
    this.writeFiltersToQueryParams();
  }

  private readFiltersFromQueryParams(): void {
    if (typeof window === 'undefined') return;
    const params = new URLSearchParams(window.location.search);
    const q = params.get('q');
    if (q != null) this.searchQuery.set(q);
    const owner = params.get('owner');
    if (owner) this.activeClientFilter.set(owner);
    const dependsOn = params.get('dependsOn');
    if (dependsOn) this.activeDependsOnFilter.set(dependsOn);
    const tagsCsv = params.get('tag');
    if (tagsCsv) {
      const tags = new Set(tagsCsv.split(',').filter(Boolean));
      if (tags.size > 0) this.commitTagFilter(tags);
    }
    const type = params.get('type');
    if (type) this.activeTypeFilter.set(new Set([type]));
  }

  private writeFiltersToQueryParams(): void {
    if (typeof window === 'undefined') return;
    const params = new URLSearchParams(window.location.search);
    const q = this.searchQuery();
    if (q) params.set('q', q); else params.delete('q');
    const owner = this.activeClientFilter();
    if (owner) params.set('owner', owner); else params.delete('owner');
    const dependsOn = this.activeDependsOnFilter();
    if (dependsOn) params.set('dependsOn', dependsOn); else params.delete('dependsOn');
    const tags = [...this.activeTagFilter()];
    if (tags.length > 0) params.set('tag', tags.join(',')); else params.delete('tag');
    const type = this.activeType();
    if (type) params.set('type', type); else params.delete('type');
    const qs = params.toString();
    const target =
      window.location.pathname
      + (qs ? `?${qs}` : '')
      + (window.location.hash || '');
    if (target !== window.location.pathname + window.location.search + (window.location.hash || '')) {
      history.replaceState(null, '', target);
    }
  }
}

const SHARED_TAG_FILTERS_KEY = 'sharedTagFilters';
/** AGT-5129: a held full board is read again at most this often while snapshots arrive. */
const FULL_BOARD_REFRESH_MS = 30_000;

function sortedOrNull(values: ReadonlySet<string> | null): string[] | null {
  return values ? [...values].sort() : null;
}

function safeParseStringArray(raw: string | null): string[] {
  if (!raw) return [];
  try {
    const parsed = JSON.parse(raw);
    return Array.isArray(parsed) ? parsed.filter((s): s is string => typeof s === 'string') : [];
  } catch {
    return [];
  }
}

function integrationAlertTaskRef(projectName: string, taskId: string): string {
  return `${projectName}\u0000${taskId}`.toLowerCase();
}

const EMPTY_TASK_REFS: ReadonlySet<string> = new Set<string>();

/** True when the task is a dependent held back only by a missing release. */
function isWaitingForRelease(job: TaskInfo): boolean {
  return job.waitsOn?.anyWaitingForRelease === true
    || (job.waitsOn?.items ?? []).some(item => item.waitingForRelease === true);
}

/**
 * AGT-2709 - the release targets the visible dependents are waiting for. The
 * pending-release state lives on the dependent's `waitsOn` overlay; the target
 * itself only carries a `released: false` that is indistinguishable from "no
 * gate at all", so the target set is collected from the dependents rather than
 * read off each card.
 */
function collectPendingReleaseTargets(grouped: GroupedJobs): ReadonlySet<string> {
  const refs = new Set<string>();
  for (const lane of Object.values(grouped)) {
    if (!Array.isArray(lane)) continue;
    for (const job of lane as TaskInfo[]) {
      // The card lists every release-waiting target by key, including those
      // beyond the few items it carries as labels.
      const keys = job.waitsOn?.releaseTargetKeys
        ?? (job.waitsOn?.items ?? []).filter(item => item.waitingForRelease === true).map(item => item.key);
      for (const key of keys) refs.add(releaseTargetRef(key));
    }
  }
  return refs;
}

/** Dependency edges name their target by its card key; compare case-insensitively. */
function releaseTargetRef(key: string | null | undefined): string {
  return (key ?? '').trim().toUpperCase();
}

const TYPE_FILTER_ICONS: Readonly<Record<string, IconName | undefined>> = { bug: 'bug', feature: 'sparkles', chore: 'circle' };

function typeFilterLabel(value: string): string {
  switch (value) {
    case 'bug': return 'Bugs';
    case 'feature': return 'Features';
    case 'chore': return 'Chores';
    default: return value;
  }
}


function countTasks(grouped: GroupedJobs, totals?: GroupedJobsResponse['laneTotals']): number {
  return (Object.keys(grouped) as (keyof GroupedJobs)[])
    .filter(lane => lane !== 'review')
    .reduce((sum, lane) => sum + (totals?.[lane]
      ?? (lane === 'autoReview' ? grouped.autoReview?.length ?? grouped.review?.length : grouped[lane]?.length)
      ?? 0), 0);
}
