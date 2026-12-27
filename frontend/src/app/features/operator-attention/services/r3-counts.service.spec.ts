import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import type { WorkbenchOverview, WorkbenchOverviewItem } from '../../../models/project-docs.model';
import type { GroupedJobs, TaskInfo } from '../../../models/task.model';
import { DossierCatalogueService } from '../../../services/dossier-catalogue.service';
import { ShellAccessService } from '../../../services/shell-access.service';
import { WorkspaceScopeService } from '../../../services/workspace-scope.service';
import type { OperatorAttentionItem } from '../models/operator-attention.model';
import { ReadStatus } from '../../../utils/first-load';
import { OperatorAttentionService } from './operator-attention.service';
import { R3CountsService } from './r3-counts.service';

const card = (key: string) => ({ id: key, key, title: key, projectName: 'Alpha' } as TaskInfo);
const fact = (type: string, key: string, project = 'Alpha'): OperatorAttentionItem => ({
  id: type + key, type, project, cardKey: key, cards: [key], title: key, reason: 'Waiting',
  observedAt: '2026-12-16T08:00:00Z', suggestedOperations: [],
});
const document = (status: string, valid = true) => ({ workbench: { status, valid } }) as WorkbenchOverviewItem;

function setup() {
  const escalated = Array.from({ length: 12 }, (_, i) => card('ESC-' + i));
  const humanReview = Array.from({ length: 15 }, (_, i) => card('REV-' + i));
  const grouped = signal({ escalated, humanReview } as GroupedJobs);
  const attention = signal<OperatorAttentionItem[]>([]);
  const overview = signal<WorkbenchOverview | null>(null);
  const scope = signal('Alpha');
  const operator = signal(true);
  const boardRead = new ReadStatus(() => undefined);
  const factsRead = new ReadStatus(() => undefined);
  TestBed.configureTestingModule({ providers: [
    { provide: DossierCatalogueService, useValue: { overview } },
    { provide: WorkspaceScopeService, useValue: { grouped, boardRead, includes: (project: string) => project === scope() } },
    { provide: OperatorAttentionService, useValue: { decisions: attention, factsRead } },
    { provide: ShellAccessService, useValue: { operator } },
  ] });
  return { r3: TestBed.inject(R3CountsService), grouped, attention, overview, scope, operator, boardRead, factsRead };
}

describe('R3CountsService', () => {
  it('counts the waiting rows immediately and reconciles later facts with their existing cards', () => {
    const { r3, grouped, attention } = setup();
    expect(r3.counts()).toMatchObject({ escalatedCount: 12, humanReviewCount: 15, decisionsTotal: 27 });
    attention.set([
      fact('escalation.opened', 'ESC-0'),
      fact('human-review.ready', 'REV-0'),
      fact('decision-card.opened', 'DEC-1'),
      fact('human-review.ready', 'OUT-1', 'Beta'),
    ]);
    expect(r3.counts()).toMatchObject({ escalatedCount: 12, humanReviewCount: 15, decisionsTotal: 27, otherDecisionsCount: 1 });
    grouped.update(lanes => ({ ...lanes, escalated: lanes.escalated.slice(0, -1) }));
    expect(r3.counts()).toMatchObject({ escalatedCount: 11, humanReviewCount: 15, decisionsTotal: 26 });
    expect(r3.panels().map(panel => panel.count)).toEqual([11, 15, 1]);
  });

  it('knows the decision counts once the board answered and the attention facts settled (AGT-5403)', () => {
    const { r3, boardRead, factsRead } = setup();
    expect(r3.decisionsRead.state()).toBe('not-loaded');
    boardRead.succeed();
    expect(r3.decisionsRead.loadedAt()).toBeNull();
    factsRead.fail();
    expect(r3.decisionsRead.state()).toBe('loaded');
    boardRead.fail();
    expect(r3.decisionsRead.state()).toBe('failed');
  });

  it('counts pending releases and sorts them by the Ready cards they hold back (AGT-5389)', () => {
    const { r3, attention } = setup();
    const release = (key: string, readyCount: number) => ({ ...fact('release.pending', key),
      pendingRelease: { jobId: key, watchPath: '/alpha', waitingCards: [], waitingCount: 3, freedCount: 3, readyCount, canRelease: true } });
    attention.set([release('FIN-1', 1), release('FIN-2', 3), release('FIN-3', 0), fact('decision-card.opened', 'DEC-1')]);
    expect(r3.counts()).toMatchObject({ escalatedCount: 12, humanReviewCount: 15, pendingReleaseCount: 3, decisionsTotal: 30,
      otherDecisionsCount: 1 });
    expect(r3.panels().map(panel => panel.key)).toEqual(['release', 'escalated', 'human-review', 'other']);
    expect(r3.panels()[0].groups[0].rows.map(row => row.key)).toEqual(['FIN-2', 'FIN-1', 'FIN-3']);
  });

  it('reacts to workspace and access changes', () => {
    const { r3, grouped, attention, scope, operator } = setup();
    grouped.set({ escalated: [], humanReview: [] } as unknown as GroupedJobs);
    attention.set([fact('human-review.ready', 'REV-1'), fact('escalation.opened', 'ESC-1', 'Beta')]);
    expect(r3.counts()).toMatchObject({ escalatedCount: 0, humanReviewCount: 1 });
    scope.set('Beta');
    expect(r3.counts()).toMatchObject({ escalatedCount: 1, humanReviewCount: 0 });
    operator.set(false);
    expect(r3.panels()).toEqual([]);
    expect(r3.counts().decisionsTotal).toBe(0);
  });

  it('keeps archive and active counts on the same catalogue snapshot, including legacy statuses', () => {
    const { r3, overview } = setup();
    expect(r3.counts().activeDocsCount).toBeUndefined();
    const items = [
      ...Array.from({ length: 86 }, () => document('active')),
      document('documented'),
      ...Array.from({ length: 64 }, () => document('archived')),
      document('active', false),
    ];
    overview.set({ items } as WorkbenchOverview);
    expect(r3.counts()).toMatchObject({ activeDocsCount: 87, archivedDocsCount: 64 });
    overview.set({ items: [document('archived'), ...items.slice(1)] } as WorkbenchOverview);
    expect(r3.counts()).toMatchObject({ activeDocsCount: 86, archivedDocsCount: 65 });
    overview.set({ items: [] } as unknown as WorkbenchOverview);
    expect(r3.counts()).toMatchObject({ activeDocsCount: 0, archivedDocsCount: 0 });
  });
});
