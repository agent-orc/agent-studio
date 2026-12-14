import type {
  Milestone, MilestoneAreaChange, MilestoneCodeChange, MilestoneDay, MilestoneFilter, MilestoneList, MilestoneModelUsage,
} from '../models/milestone';

/**
 * Milestone fixtures for the Progress & Story specs and Playwright tests
 * (AGT-5026), shaped like `GET /api/projects/{project}/milestones` of
 * AGT-5024. Screenshot URLs point at `/fixture-shots/<view>.png`; the
 * Playwright spec serves Increment 3 reference images there.
 *
 * `fixtureMilestoneList` answers a filter the way the contract describes it
 * (docs/system/contracts/milestones.md, "List"), so a routed page sees
 * consistent counts while seen marks and course corrections change.
 */
/** The demo stack's project (repository folder `projects/demo-app`, route slug `demo-app`). */
export const FIXTURE_PROJECT = 'Demo App';
export const FIXTURE_CALLER = 'human:owner';

function code(areas: MilestoneAreaChange[], extra: Partial<MilestoneCodeChange> = {}): MilestoneCodeChange {
  return {
    state: 'compared', fromMilestoneId: null, fromCommit: null, note: null, areas,
    filesChanged: areas.reduce((sum, area) => sum + area.filesChanged, 0),
    linesAdded: areas.reduce((sum, area) => sum + area.linesAdded, 0),
    linesRemoved: areas.reduce((sum, area) => sum + area.linesRemoved, 0),
    testFilesChanged: 0, testLinesAdded: 0, testLinesRemoved: 0, topFiles: [],
    ...extra,
  };
}

function shot(view: string, cardKey: string, takenAt: string, caption = view) {
  return { cardKey, takenAt, relativePath: `results/${view}.png`, url: `/fixture-shots/${view}.png`, caption };
}

function usage(models: MilestoneModelUsage[], cards: number) {
  return {
    cards,
    tokens: models.reduce((sum, model) => sum + model.tokens, 0),
    cost: Math.round(models.reduce((sum, model) => sum + model.cost, 0) * 100) / 100,
    allPriced: true,
    models,
  };
}

const BASE = {
  project: FIXTURE_PROJECT, sourceKind: 'release', decisionReason: null, previousMilestoneId: null,
  seenBy: [] as string[], courseCorrections: [], secondOpinion: null, decisions: [],
};

/** Four milestones over three UTC days: confirmed by a team member, proposed, confirmed with a correction, confirmed by the owner. */
export function fixtureMilestones(): Milestone[] {
  return [
    {
      ...BASE,
      id: 'MS-4', name: 'Concept review without Escalated and the side by side preview', sourceRef: '2026.12.3',
      commit: '6cd4125a9e0f4b7c8d1e2f3a4b5c6d7e8f9a0b1c', category: 'ui',
      story: 'Concept cards no longer block daily work and never turn red. The review shows two previews side by side.',
      proposedBy: 'Chronicler', state: 'confirmed', decisionRecordKey: 'DEC-DEMO-58',
      createdAt: '2026-12-13T21:20:00Z', decidedAt: '2026-12-13T21:40:00Z',
      decidedBy: 'Chief of staff', decidedByKind: 'team-member',
      secondOpinion: { by: 'Quality lead', kind: 'team-member', verdict: 'Agreed' },
      pitch: 'The team lead released DEC-DEMO-55 and DEC-DEMO-56 so the next two cards could start the same evening.',
      previousMilestoneId: 'MS-2',
      decisions: [
        { key: 'DEC-DEMO-58', choice: 'confirm', decidedBy: 'Chief of staff', decidedByKind: 'team-member', relation: 'decision' },
        { key: 'DEC-DEMO-55', choice: 'Inline permission card', decidedBy: 'Chief of staff', decidedByKind: 'team-member', relation: 'card', cardKey: 'DEMO-17' },
        { key: 'DEC-DEMO-56', choice: 'Warm local CLIs', decidedBy: 'Owner', decidedByKind: 'owner', relation: 'card', cardKey: 'DEMO-17' },
      ],
      codeChange: code([
        { area: 'frontend/src/app/features/board', filesChanged: 6, linesAdded: 1240, linesRemoved: 120 },
        { area: 'backend/Features/Concepts', filesChanged: 4, linesAdded: 520, linesRemoved: 40 },
        { area: 'docs/design', filesChanged: 2, linesAdded: 180, linesRemoved: 25 },
      ], {
        fromMilestoneId: 'MS-2', fromCommit: '1a2b3c4d5e6f7a8b9c0d1e2f3a4b5c6d7e8f9a0b',
        testFilesChanged: 3, testLinesAdded: 410, testLinesRemoved: 12,
        topFiles: [
          { path: 'frontend/src/app/features/board/concept-review/concept-review.ts', linesAdded: 693, linesRemoved: 0 },
          { path: 'backend/Features/Concepts/ConceptReviewService.cs', linesAdded: 309, linesRemoved: 22 },
          { path: 'frontend/src/app/features/board/concept-review/concept-review.spec.ts', linesAdded: 240, linesRemoved: 0 },
          { path: 'docs/design/README.md', linesAdded: 42, linesRemoved: 2 },
        ],
      }),
      uiChange: {
        viewsChanged: 2,
        views: [
          { view: 'board', route: '#/board', before: shot('board-before', 'DEMO-15', '2026-12-12T18:00:00Z'), after: shot('board-after', 'DEMO-17', '2026-12-13T21:05:00Z') },
          { view: 'concept-review', route: null, before: shot('concept-before', 'DEMO-15', '2026-12-12T18:10:00Z'), after: shot('concept-after', 'DEMO-17', '2026-12-13T21:10:00Z') },
        ],
      },
      usage: usage([
        { model: 'claude-opus-5-5', tokens: 246_000, cost: 1.88 },
        { model: 'claude-sonnet-5-5', tokens: 100_000, cost: 0.5 },
      ], 2),
    },
    {
      ...BASE,
      id: 'MS-3', name: 'Team member chat with routing and memory', sourceKind: 'goal', sourceRef: 'G-4',
      commit: '5bd3014f8e9d0c1b2a3f4e5d6c7b8a9f0e1d2c3b', category: 'chat',
      story: 'Messages to @name reach the right team member; a hand-over keeps its context.',
      proposedBy: 'Chronicler', state: 'proposed', decisionRecordKey: null,
      createdAt: '2026-12-13T19:45:00Z', decidedAt: null, decidedBy: null, decidedByKind: null, pitch: null,
      previousMilestoneId: 'MS-2',
      codeChange: code([
        { area: 'frontend/src/app/features/chat', filesChanged: 5, linesAdded: 980, linesRemoved: 110 },
      ], { fromMilestoneId: 'MS-2', testFilesChanged: 1, testLinesAdded: 120, testLinesRemoved: 0,
        topFiles: [{ path: 'frontend/src/app/features/chat/routing.ts', linesAdded: 520, linesRemoved: 60 }] }),
      uiChange: { viewsChanged: 0, views: [] },
      usage: usage([{ model: 'claude-opus-5-5', tokens: 466_000, cost: 3.1 }], 3),
    },
    {
      ...BASE,
      id: 'MS-2', name: 'Five host fleet with time series', sourceRef: '2026.12.2',
      commit: '1a2b3c4d5e6f7a8b9c0d1e2f3a4b5c6d7e8f9a0b', category: 'ops',
      story: 'Monitoring shows all five compute hosts with CPU, memory, storage and coding slots over time.',
      proposedBy: 'Chronicler', state: 'confirmed', decisionRecordKey: 'DEC-DEMO-51',
      createdAt: '2026-12-12T16:30:00Z', decidedAt: '2026-12-12T17:00:00Z',
      decidedBy: 'Chief of staff', decidedByKind: 'team-member',
      pitch: 'Four parallel shards cut the slowest host from 15 to 5 minutes.',
      previousMilestoneId: 'MS-1',
      decisions: [{ key: 'DEC-DEMO-51', choice: 'confirm', decidedBy: 'Chief of staff', decidedByKind: 'team-member', relation: 'decision' }],
      courseCorrections: [{
        id: 'CC-1', text: 'Show the slot limits per host as well.', author: FIXTURE_CALLER,
        at: '2026-12-12T20:00:00Z', state: 'open', decisionRecordKey: 'DEC-DEMO-52',
      }],
      seenBy: [FIXTURE_CALLER],
      codeChange: code([
        { area: 'frontend/src/app/features/structure', filesChanged: 7, linesAdded: 820, linesRemoved: 210 },
        { area: 'backend/Features/Operations', filesChanged: 5, linesAdded: 690, linesRemoved: 180 },
      ], { fromMilestoneId: 'MS-1', testFilesChanged: 2, testLinesAdded: 260, testLinesRemoved: 30,
        topFiles: [{ path: 'frontend/src/app/features/structure/fleet/fleet.ts', linesAdded: 520, linesRemoved: 90 }] }),
      uiChange: {
        viewsChanged: 1,
        views: [{ view: 'operations', route: '#/workspace/operations/structure', before: shot('operations-before', 'DEMO-11', '2026-12-10T09:00:00Z'), after: shot('operations-after', 'DEMO-13', '2026-12-12T16:00:00Z') }],
      },
      usage: usage([
        { model: 'claude-opus-5-5', tokens: 448_000, cost: 3.12 },
        { model: 'claude-haiku-5-5', tokens: 200_000, cost: 1.0 },
      ], 4),
    },
    {
      ...BASE,
      id: 'MS-1', name: 'Versioned roles and documents', sourceKind: 'concept', sourceRef: 'DEMO-4',
      commit: '0f1e2d3c4b5a69788796a5b4c3d2e1f0a9b8c7d6', category: 'governance',
      story: 'Every change to a role, goal or document now records a version.',
      proposedBy: 'Chronicler', state: 'confirmed', decisionRecordKey: 'DEC-DEMO-14',
      createdAt: '2026-12-10T08:15:00Z', decidedAt: '2026-12-10T09:00:00Z',
      decidedBy: 'Owner', decidedByKind: 'owner',
      pitch: 'Versions make every later decision traceable to the exact role text.',
      decisions: [{ key: 'DEC-DEMO-14', choice: 'confirm', decidedBy: 'Owner', decidedByKind: 'owner', relation: 'decision' }],
      seenBy: [FIXTURE_CALLER],
      codeChange: code([], { state: 'first-milestone', note: 'The first milestone of the project has nothing to compare with.' }),
      uiChange: { viewsChanged: 0, views: [] },
      usage: usage([{ model: 'claude-opus-5-5', tokens: 520_000, cost: 3.28 }], 5),
    },
  ];
}

/** The list answer for one filter over `milestones`, as the API computes it for `caller`. */
export function fixtureMilestoneList(milestones: readonly Milestone[], filter: MilestoneFilter = 'all', caller = FIXTURE_CALLER): MilestoneList {
  const listed = milestones.filter(milestone => {
    switch (filter) {
      case 'unread': return !milestone.seenBy.includes(caller);
      case 'autonomous': return milestone.state === 'confirmed' && milestone.decidedByKind === 'team-member';
      case 'ui': case 'ops': return milestone.category === filter;
      default: return true;
    }
  });
  const records = new Map(milestones.flatMap(milestone => milestone.decisions)
    .filter(decision => decision.choice !== null).map(decision => [decision.key, decision.decidedByKind]));
  const team = [...records.values()].filter(kind => kind === 'team-member').length;
  const owner = [...records.values()].filter(kind => kind === 'owner').length;
  return {
    milestones: listed.map(milestone => structuredClone(milestone)),
    summary: {
      unreadCount: milestones.filter(milestone => !milestone.seenBy.includes(caller)).length,
      openCourseCorrections: milestones.flatMap(milestone => milestone.courseCorrections
        .filter(correction => correction.state === 'open')
        .map(correction => ({ milestoneId: milestone.id, id: correction.id, text: correction.text, author: correction.author,
          at: correction.at, decisionRecordKey: correction.decisionRecordKey })))
        .sort((a, b) => Date.parse(b.at) - Date.parse(a.at)),
      autonomyShare: team + owner === 0 ? null : Math.round(team / (team + owner) * 10_000) / 10_000,
      teamMemberDecisions: team,
      ownerDecisions: owner,
      codeChangeByArea: sumAreas(listed),
    },
    days: rollupDays(listed),
  };
}

function sumAreas(milestones: readonly Milestone[]): MilestoneAreaChange[] {
  const byArea = new Map<string, MilestoneAreaChange>();
  for (const area of milestones.flatMap(milestone => milestone.codeChange.areas)) {
    const sum = byArea.get(area.area) ?? { area: area.area, filesChanged: 0, linesAdded: 0, linesRemoved: 0 };
    byArea.set(area.area, { area: area.area, filesChanged: sum.filesChanged + area.filesChanged,
      linesAdded: sum.linesAdded + area.linesAdded, linesRemoved: sum.linesRemoved + area.linesRemoved });
  }
  return [...byArea.values()].sort((a, b) => (b.linesAdded + b.linesRemoved) - (a.linesAdded + a.linesRemoved));
}

function rollupDays(milestones: readonly Milestone[]): MilestoneDay[] {
  const byDate = new Map<string, Milestone[]>();
  for (const milestone of milestones) {
    const date = milestone.createdAt.slice(0, 10);
    byDate.set(date, [...(byDate.get(date) ?? []), milestone]);
  }
  return [...byDate.entries()].sort(([a], [b]) => b.localeCompare(a)).map(([date, day]) => {
    const models = new Map<string, MilestoneModelUsage>();
    for (const model of day.flatMap(milestone => milestone.usage.models)) {
      const sum = models.get(model.model) ?? { model: model.model, tokens: 0, cost: 0 };
      models.set(model.model, { model: model.model, tokens: sum.tokens + model.tokens, cost: Math.round((sum.cost + model.cost) * 100) / 100 });
    }
    return {
      date,
      milestoneCount: day.length,
      linesAdded: day.reduce((sum, milestone) => sum + milestone.codeChange.linesAdded, 0),
      linesRemoved: day.reduce((sum, milestone) => sum + milestone.codeChange.linesRemoved, 0),
      viewsChanged: day.reduce((sum, milestone) => sum + milestone.uiChange.viewsChanged, 0),
      tokens: day.reduce((sum, milestone) => sum + milestone.usage.tokens, 0),
      cost: Math.round(day.reduce((sum, milestone) => sum + milestone.usage.cost, 0) * 100) / 100,
      models: [...models.values()].sort((a, b) => b.tokens - a.tokens),
    };
  });
}
