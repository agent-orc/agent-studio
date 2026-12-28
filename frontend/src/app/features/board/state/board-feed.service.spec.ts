import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { StudioTab } from '../../../core/navigation/studio-tab';
import { ProjectLookupService } from '../../../services/project-lookup.service';
import { TaskService } from '../../../services/task.service';
import { BoardFeedService } from './board-feed.service';
import { BoardFiltersService } from './board-filters.service';

describe('BoardFeedService', () => {
  const allBoards = { kind: 'board', projectName: '__all__' } as StudioTab;
  const slim = signal(false);
  const filtered = signal(false);
  const registry = signal<'not-loaded' | 'loaded' | 'failed'>('not-loaded');
  let reads: string[];
  let feed: BoardFeedService;

  beforeEach(() => {
    slim.set(false); filtered.set(false); registry.set('not-loaded');
    reads = [];
    TestBed.configureTestingModule({ providers: [
      { provide: TaskService, useValue: {
        slimBoard: slim,
        readSlimBoard: vi.fn(() => { slim.set(true); reads.push('slim'); }),
        expectBoardCards: vi.fn(() => reads.push('expect')),
        readBoardCards: vi.fn((whole: boolean) => { slim.set(false); reads.push(whole ? 'whole' : 'paged'); }),
      } },
      { provide: BoardFiltersService, useValue: { hasBoardFilter: filtered } },
      { provide: ProjectLookupService, useValue: { registryRead: { state: registry } } },
    ] });
    feed = TestBed.inject(BoardFeedService);
  });

  it('starts a page without cards with the small board and reads the cards once for the first page with them', () => {
    feed.start({ kind: 'team' } as StudioTab);
    feed.open({ kind: 'decision-desk' } as StudioTab);
    expect(reads).toEqual(['slim']);
    feed.open({ kind: 'overview' } as unknown as StudioTab);
    feed.open({ kind: 'team' } as StudioTab);
    feed.open({ kind: 'overview' } as unknown as StudioTab);
    expect(reads).toEqual(['slim', 'paged']);
  });

  it.each([
    [{ kind: 'board', projectName: 'Demo' }, 'whole'],
    [{ kind: 'goal', id: 'goal-1' }, 'whole'],
    [{ kind: 'overview' }, 'paged'],
    [null, 'paged'],
  ])('starts %o with one %s read', (page, read) => {
    feed.start(page as StudioTab | null);
    TestBed.tick();
    expect(reads).toEqual([read]);
  });

  it('lets the board of all projects wait for the registry, which tells whether a workspace limits it', () => {
    feed.start(allBoards);
    TestBed.tick();
    expect(reads).toEqual(['expect']);
    filtered.set(true);
    registry.set('loaded');
    TestBed.tick();
    expect(reads).toEqual(['expect', 'whole']);
    registry.set('failed');
    TestBed.tick();
    expect(reads).toHaveLength(2);
  });

  it('reads the pages when the registry failed, and nothing after the stop', () => {
    feed.start(allBoards);
    registry.set('failed');
    TestBed.tick();
    expect(reads).toEqual(['expect', 'paged']);
    slim.set(true);
    feed.stop();
    feed.open({ kind: 'overview' } as unknown as StudioTab);
    expect(reads).toHaveLength(2);
  });
});
