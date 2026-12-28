import { Injectable, effect, inject, signal, untracked } from '@angular/core';
import { pageShowsCards } from '../../../core/navigation/board-need';
import type { StudioRoute } from '../../../core/navigation/studio-route';
import type { StudioTab } from '../../../core/navigation/studio-tab';
import { ProjectLookupService } from '../../../services/project-lookup.service';
import { TaskService } from '../../../services/task.service';
import { BoardFiltersService } from './board-filters.service';

type Page = StudioRoute | StudioTab;

/**
 * Decides what the first board read of a page asks for (AGT-5641), so a page
 * loads the board once: the slim board without cards, the paged board with
 * cards, and the whole board where a filter needs every card. Once a page with
 * cards was open, the feed keeps the cards, so going back paints at once.
 */
@Injectable({ providedIn: 'root' })
export class BoardFeedService {
  private readonly tasks = inject(TaskService);
  private readonly filters = inject(BoardFiltersService);
  private readonly lookup = inject(ProjectLookupService);
  private started = false;
  /** An all-projects Taskboard waits for the registry: only it tells whether a workspace limits the cards. */
  private readonly waitsForScope = signal(false);

  constructor() {
    effect(() => {
      if (!this.waitsForScope()) return;
      const filtered = this.filters.hasBoardFilter();
      if (!filtered && this.lookup.registryRead.state() === 'not-loaded') return;
      untracked(() => {
        this.waitsForScope.set(false);
        this.tasks.readBoardCards(filtered);
      });
    });
  }

  /** The first read, for the page the address names. */
  start(page: Page | null): void {
    this.started = true;
    if (pageShowsCards(page)) this.readCards(page);
    else this.tasks.readSlimBoard();
  }

  stop(): void {
    this.started = false;
    this.waitsForScope.set(false);
  }

  /** A page opened later; only the change from the slim board to cards reads again. */
  open(page: Page | null): void {
    if (this.started && page && this.tasks.slimBoard() && pageShowsCards(page)) this.readCards(page);
  }

  private readCards(page: Page | null): void {
    // The page of a goal lists its cards from every lane.
    if (page?.kind === 'goal') this.tasks.readBoardCards(true);
    else if (page?.kind !== 'board') this.tasks.readBoardCards(false);
    else if (('projectSlug' in page && page.projectSlug) || ('projectName' in page && page.projectName !== '__all__'))
      this.tasks.readBoardCards(true);
    else {
      this.tasks.expectBoardCards();
      this.waitsForScope.set(true);
    }
  }
}
