// Builds prototype-inc3/capture-1213.js from the studio-op task dump of 13 Dec 2026.
const fs = require('fs');
const [src, out] = process.argv.slice(2);
const all = require(src);
const CAPTURED = '2026-12-13T20:07:00Z';
const short = s => s.replace(/\s+/g, ' ').trim();
const laneName = {
  '0-backlog': 'Backlog', '1-preparation': 'Preparation', '2-ready': 'Ready', '3-progress': 'In progress',
  '4-auto-review': 'Auto review', '5-human-review': 'Human review', '5e-escalated': 'Escalated',
};
const open = all.filter(t => laneName[t.state]);
const prefix = k => k.split('-')[0];
const projects = {};
for (const t of all) {
  const p = projects[t.projectName] ??= { key: prefix(t.key), name: t.projectName, open: 0, lanes: {}, completed5d: 0, completed1d: 0 };
  if (laneName[t.state]) { p.open++; p.lanes[t.state] = (p.lanes[t.state] || 0) + 1; }
}
const since5 = Date.parse('2026-12-08T20:07:00Z');
const since1 = Date.parse('2026-12-12T20:07:00Z');
const perDay = {};
for (const t of all.filter(t => t.state === '6-completed')) {
  const at = Date.parse(t.enteredLaneAt);
  if (at > since5) projects[t.projectName].completed5d++;
  if (at > since1) projects[t.projectName].completed1d++;
  const day = (t.enteredLaneAt || '').slice(0, 10);
  if (day >= '2026-12-01') perDay[day] = (perDay[day] || 0) + 1;
}
const recentDone = all.filter(t => t.state === '6-completed' && Date.parse(t.enteredLaneAt) > since1)
  .sort((a, b) => b.enteredLaneAt.localeCompare(a.enteredLaneAt)).slice(0, 24)
  .map(t => ({ key: t.key, title: short(t.title), project: prefix(t.key), model: t.model, at: t.enteredLaneAt }));
const lanes = Object.fromEntries(Object.keys(laneName).map(l => [l, open.filter(t => t.state === l).length]));
const cards = open.map(t => ({
  key: t.key, title: short(t.title), lane: t.state, project: prefix(t.key), projectName: t.projectName,
  model: t.model, level: t.thinkingLevel, type: t.taskType || 'feature', cli: t.cliType,
  enteredLaneAt: t.enteredLaneAt, lastActivity: t.lastActivity, tags: (t.tags || []).slice(0, 4),
}));
const data = {
  capturedAt: CAPTURED,
  source: 'studio-op get /api/tasks and studio-op snap, studio.example.com, 13 Dec 2026 20:07 UTC',
  laneName, lanes, openTotal: open.length,
  completedTotal: all.filter(t => t.state === '6-completed').length,
  archivedTotal: 2413,
  completedPerDay: perDay,
  projects: Object.values(projects).filter(p => p.open || p.completed5d).sort((a, b) => b.open - a.open),
  cards, recentDone,
  escalations: {
    'AGT-4408': { since: '2026-12-01T12:08Z', kind: 'Agent blocker', reason: 'The agent reported a blocker: h11-codex-delivery-proof.' },
    'AGT-3383': { since: '2026-12-09T08:52Z', kind: 'Owner decision', reason: 'Delivered SM-D6 option H3 with a Stage 2 migration guide; cutover and rollback need an owner decision.' },
    'AGT-4930': { since: '2026-12-10T07:53Z', kind: 'Missing input', reason: 'The run needs the local prototype sessions or their exported handoff; baseline 0ca83329 is not in the worktree.' },
    'AGT-4492': { since: '2026-12-08T22:31Z', kind: 'Agent blocker', reason: 'The agent reported a blocker: reserved-worker-unavailable.' },
    'AGT-4607': { since: '2026-12-06T21:24Z', kind: 'Missing input', reason: 'The agent reported a blocker: owner-card-export-missing.' },
    'AGT-4852': { since: '2026-12-10T22:27Z', kind: 'Review infrastructure', reason: 'Review report exceeded the 512 KiB settlement journal limit after compaction; infrastructure retry budget exhausted.' },
    'AGT-4860': { since: '2026-12-10T22:27Z', kind: 'Review infrastructure', reason: 'Baseline verify-14 exited 1 without a test result (DependencyMap.Tests run with --no-build); retry budget exhausted.' },
    'AGT-4816': { since: '2026-12-09T16:10Z', kind: 'Integration', reason: 'Reviewed delivery attribution is pending: the delivery carries no task-owned commit outside the integration branch.' },
    'SPJ-22': { since: '2026-12-06T17:21Z', kind: 'Agent blocker', reason: 'Sample escalation reason.' },
    'SPA-86': { since: '2026-12-01T23:22Z', kind: 'Host environment', reason: 'Sample escalation reason.' },
  },
  autoReview: { 'AGT-4977': 'Review verdict ProductFailure; delivery ref not yet integrated.' },
  running: ['AGT-4965'],
  quota: [
    { cli: 'Claude', window: 'Weekly (all models)', used: 44, resets: '2026-12-15T12:00Z', fresh: true },
    { cli: 'Codex', window: 'Weekly', used: 5, resets: '2026-12-19T04:18Z', fresh: true },
    { cli: 'Gemini', window: 'Not reported', used: null, resets: null, fresh: false },
  ],
  deploy: {
    number: 82, commit: 'ae2e8dd92', image: '0.9.5-ae2e8dd92', liveSince: '2026-12-13T10:52Z',
    previous: [
      { number: 81, commit: '6645008f2', at: '2026-12-10T20:55Z' },
      { number: 80, commit: 'c003204c1', at: '2026-12-10T12:21Z' },
      { number: 79, commit: 'f5173738d', at: '2026-12-09T22:40Z' },
      { number: 78, commit: 'e1aaf37af', at: '2026-12-09T11:08Z' },
    ],
    hosts: ['agent-runner-01 (coding and review)', 'kori-gate (gate worker)', 'KORI review host 0.9.56'],
    verify: { red: 6, productRed: 0, note: 'Verify 6 red after Deploy 82, none caused by the product (AGT-4981).' },
  },
};
fs.writeFileSync(out, `// Agent Studio prototype, increment 3: board capture.\n// ${data.source}\n// Generated; do not edit by hand.\nwindow.STUDIO_CAPTURE = ${JSON.stringify(data, null, 1)};\n`);
console.log('open', data.openTotal, JSON.stringify(lanes), 'projects', data.projects.length, 'recentDone', recentDone.length, 'perDay', JSON.stringify(perDay));
