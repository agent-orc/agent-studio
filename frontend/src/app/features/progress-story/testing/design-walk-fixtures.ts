import type { DesignWalk, DesignWalkFinding, DesignWalkList } from '../models/design-walk';

/**
 * Design walk fixtures for the Progress & Story specs and Playwright tests
 * (AGT-5057), shaped like `GET /api/projects/{project}/design-walks`.
 * Capture URLs point at `/fixture-walks/<walk>/<view>-<theme>.png`; the
 * Playwright spec serves the pinned Design walk reference images there.
 */
export const FIXTURE_WALK = 'design-walk-2026-12-11';
export const FIXTURE_PREVIOUS_WALK = 'design-walk-2026-12-04';

function capture(walkId: string, view: string, theme: string) {
  const path = `${walkId}/${view}-${theme}.png`;
  return { walkId, path, url: `/fixture-walks/${path}` };
}

function finding(view: string, theme: string, ruleId: string, region: string, first = false): DesignWalkFinding {
  return {
    view, theme, ruleId, region,
    before: first ? null : capture(FIXTURE_PREVIOUS_WALK, view, theme),
    after: capture(FIXTURE_WALK, view, theme),
  };
}

export function fixtureDesignWalks(): DesignWalk[] {
  return [
    {
      id: FIXTURE_WALK, date: '2026-12-11', week: '2026-W50', publishedAt: '2026-12-11T07:04:00Z',
      previousWalkId: FIXTURE_PREVIOUS_WALK, findingCount: 3,
      countsByRule: { 'DR-13': 2, 'DR-20': 1, 'DR-24': 0 },
      rules: [
        { ruleId: 'DR-13', kind: 'soft', statement: 'Full-surface views fill the viewport without an artificial max-width cap.', count: 2, change: 1 },
        { ruleId: 'DR-20', kind: 'soft', statement: 'At most one primary action per action group; variants follow intent.', count: 1, change: 0 },
        { ruleId: 'DR-24', kind: 'soft', statement: 'Chrome stays dense and meta information is opt-in.', count: 0, change: -2 },
      ],
      findings: [
        finding('overview', 'light', 'DR-13', 'Overview cards stop at 1200 px and leave an empty right third.'),
        finding('overview', 'dark', 'DR-13', 'Same max-width cap in the dark theme.'),
        finding('team', 'light', 'DR-20', 'Team header shows Hire and Edit team both as primary buttons.', true),
      ],
      proposals: [
        {
          itemId: 'TMI-41', title: 'Address Design walk findings in overview', state: 'accepted', project: 'Demo App',
          ruleIds: ['DR-13'], cardKey: 'DEMO-118', cardTitle: 'Address Design walk findings in overview', lane: '3-progress',
        },
        {
          itemId: 'TMI-42', title: 'Address Design walk findings in team', state: 'open', project: 'Demo App',
          ruleIds: ['DR-20'], cardKey: null, cardTitle: null, lane: null,
        },
      ],
    },
    {
      id: FIXTURE_PREVIOUS_WALK, date: '2026-12-04', week: '2026-W49', publishedAt: '2026-12-04T07:03:00Z',
      previousWalkId: null, findingCount: 3,
      countsByRule: { 'DR-13': 1, 'DR-24': 2 },
      rules: [
        { ruleId: 'DR-24', kind: 'soft', statement: 'Chrome stays dense and meta information is opt-in.', count: 2, change: null },
        { ruleId: 'DR-13', kind: 'soft', statement: 'Full-surface views fill the viewport without an artificial max-width cap.', count: 1, change: null },
      ],
      findings: [
        { ...finding('settings', 'light', 'DR-24', 'Settings repeats the workspace id under every row.'), before: null, after: capture(FIXTURE_PREVIOUS_WALK, 'settings', 'light') },
        { ...finding('settings', 'dark', 'DR-24', 'Same repeated workspace id in dark.'), before: null, after: capture(FIXTURE_PREVIOUS_WALK, 'settings', 'dark') },
        { ...finding('overview', 'light', 'DR-13', 'Overview cards stop at 1200 px.'), before: null, after: capture(FIXTURE_PREVIOUS_WALK, 'overview', 'light') },
      ],
      proposals: [
        {
          itemId: 'TMI-37', title: 'Address Design walk findings in settings', state: 'accepted', project: 'Demo App',
          ruleIds: ['DR-24'], cardKey: 'DEMO-112', cardTitle: 'Address Design walk findings in settings', lane: '6-completed',
        },
      ],
    },
  ];
}

export function fixtureDesignWalkList(project: string, walks = fixtureDesignWalks()): DesignWalkList {
  return { project, walks };
}
