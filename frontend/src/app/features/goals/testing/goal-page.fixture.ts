import type { GoalCostAccount, GoalDecision, GoalJournalEntry, GoalStatus, GoalTeam, GoalView } from '../../../models/project-goals.model';
import type { DocumentDecisionEntry, WorkbenchDocument } from '../../../models/project-docs.model';
import type { GroupedJobs, TaskInfo } from '../../../models/task.model';

const created = { at: '2026-12-21T09:00:00Z', actor: 'Operator', reason: 'Owner decision E9.', from: null, to: 'proposed' };

/** The MemoWikis migration of the goal-page mockup (prototypes/goal-page/v1), shortened to what U1 and U2 read. */
export function exampleGoal(overrides: Partial<GoalView> = {}): GoalView {
  return {
    key: 'MEMO-G10', type: 'outcome', title: 'MemoWikis migration', state: 'active', owner: 'deployment-and-hosting',
    ownerName: 'Deployment and hosting', contributors: [], measure: 'MemoWikis serves from the hosting cluster',
    targetDate: '2027-02-19', health: null, heldAs: null, check: null, threshold: null, consequence: null, reviewDate: null,
    rank: null, hardLimit: false, continuesOutcome: null, history: [created], lastStateChange: created, documents: [],
    responsible: { handle: 'hosting-lead', name: 'Harper', role: 'deployment-and-hosting', filled: true, instanceId: 'prs_harper' },
    humanOwner: 'Ada Owner', team: 'project', teamLeadRole: 'deployment-and-hosting', teamLeadInstance: 'hosting-lead',
    milestones: [
      { id: 'M3', title: 'Production switch-over', due: '2027-02-05', state: 'planned', displayState: 'planned', moves: [],
        criteria: [{ id: 'C1', text: 'Switch-over runbook reviewed', done: false }] },
      { id: 'M1', title: 'Server joins the cluster', due: '2027-01-12', state: 'reached', displayState: 'reached', moves: [],
        reachedAt: '2027-01-12T11:00:00Z', criteria: [{ id: 'C1', text: 'Node is Ready', done: true, evidenceRef: 'MEMO-36' }] },
      { id: 'M2', title: 'Stage runs with verified backup', due: '2027-01-22', state: 'planned', displayState: 'moved',
        moves: [{ at: '2027-01-16T09:30:00Z', actor: 'hosting-lead', fromDue: '2027-01-15', toDue: '2027-01-22', reason: 'Backup target not reachable.' }],
        criteria: [
          { id: 'C1', text: 'Stage runs the release commit', done: true },
          { id: 'C2', text: 'A backup restore is verified', done: false },
          { id: 'C3', text: 'Restore drill report names the time', done: false },
        ] },
    ],
    path: 'docs/goals/MEMO-G10.json', revision: 'r7', ...overrides,
  };
}

/** Two members in the project team, one in the workspace team, and one that left. */
export function exampleTeam(): GoalTeam {
  const member = (name: string, role: string, state = 'active') =>
    ({ id: `prs_${name.toLowerCase()}`, name, handle: `@${name.toLowerCase()}`, role, state });
  return {
    definition: { members: ['prs_noah', 'prs_harper', 'prs_rowan'] }, workspaceMembers: ['prs_quinn'],
    members: [member('Noah', 'Reliability engineer'), member('Harper', 'Deployment and hosting'),
      member('Rowan', 'Cost controller', 'retired'), member('Quinn', 'Quality lead'), member('Iris', 'Design lead')],
  };
}

/** The document of the kind `goal` that explains the migration (AGT-5554). */
export const examplePage = { id: 'memowikis-page', title: 'MemoWikis moves to the new cluster', entryPath: 'docs/memowikis-page/index.html' };

export function examplePageDocument(): WorkbenchDocument {
  return {
    workbench: { id: examplePage.id, key: 'MEMO-W4', title: examplePage.title, summary: 'Why and how MemoWikis moves.', status: 'decided',
      phase: null, updatedAtUtc: '2027-01-18T09:00:00Z', entryPath: examplePage.entryPath, valid: true, error: null, sourceTaskKeys: [],
      kind: 'goal', kindLabel: 'Goal', state: 'active', goals: ['MEMO-G10'] },
    html: `<!doctype html><html lang="en"><head><meta charset="utf-8"><title>${examplePage.title}</title><style>
      body{margin:0;padding:24px;font:16px/1.55 system-ui;color:CanvasText;background:Canvas} table{border-collapse:collapse;width:100%}
      td,th{border-bottom:1px solid GrayText;padding:8px 4px;text-align:left} h1{margin-top:0;font-size:26px}</style></head><body>
      <h1>${examplePage.title}</h1><p>MemoWikis runs on one old server today. After the move it runs on the hosting cluster and a restore takes one hour.</p>
      <h2>Steps</h2><table><tr><th>Step</th><th>Date</th><th>Done when</th></tr>
      <tr><td>Server joins the cluster</td><td>12 January</td><td>The node is ready</td></tr>
      <tr><td>Stage runs with a verified backup</td><td>22 January</td><td>A restore on Stage worked</td></tr>
      <tr><td>Production switch-over</td><td>5 February</td><td>All wikis answer from the cluster</td></tr></table>
      <h2>What does not change</h2><p>The addresses of the wikis and the accounts stay the same.</p></body></html>`,
    branch: 'develop', revision: null, workingTreeModified: false, fingerprint: 'f1',
  } as WorkbenchDocument;
}

/** The goal's document with three questions: two open, one answered with a comment. */
export function exampleDecisionDocument(responses?: WorkbenchDocument['workbench']['recordedResponses']): WorkbenchDocument {
  const base = examplePageDocument();
  const question = (id: string, title: string, options: readonly (readonly [string, string])[], recommended: string) =>
    `<section data-decision-id="${id}" data-decision-kind="single" data-decision-label="${title}"><h3>${title}</h3>${options.map(([key, label]) =>
      `<label data-option-id="${key}"><input type="radio" name="${id}"${key === recommended ? ' checked' : ''}>${label}</label><br>`).join('')}</section>`;
  return {
    ...base,
    workbench: { ...base.workbench, status: 'decision-pending', state: 'proposed', openDecisionCount: 3,
      recordedResponses: responses ?? [{ decisionId: 'backup', kind: 'single', selectedOptionIds: ['nightly'],
        comment: 'One day of edits is a loss we can explain.',
        commentEntries: [{ text: 'One day of edits is a loss we can explain.', by: 'Ada Owner', at: '2027-01-19T08:00:00Z' }] }] },
    html: base.html.replace('</body>', `<h2>Decisions</h2>${[
      question('backup', 'How often is a backup made?', [['nightly', 'Every night'], ['hourly', 'Every hour']], 'nightly'),
      question('window', 'When do the wikis move?', [['weekend', 'On a weekend'], ['weekday', 'On a weekday evening']], 'weekend'),
      question('old-server', 'What happens to the old server?', [['keep', 'It stays for four weeks'], ['stop', 'It stops after the move']], 'keep'),
    ].join('')}</body>`),
  } as WorkbenchDocument;
}

/**
 * The goal's document with one answer per step (AGT-5557): no card yet, in work and held, checked,
 * live, and one question that is still open. The answer without a card stands only in the page.
 */
export function exampleProgressDocument(): WorkbenchDocument {
  const base = examplePageDocument();
  const entry = (id: string, title: string, options: Record<string, string>, selected: string | null,
    progress: DocumentDecisionEntry['progress'] = null): DocumentDecisionEntry =>
    ({ id, title, question: title, options, recommended: Object.keys(options)[0], status: selected ? 'decided' : 'open', selectedOption: selected, progress });
  const card = (key: string, title: string, lane: string, live: boolean | null = false) => ({ key, title, lane, live });
  const decisionEntries = [
    entry('old-server', 'What happens to the old server?', { keep: 'It stays for four weeks', stop: 'It stops after the move' }, null),
    entry('window', 'When do the wikis move?', { weekend: 'On a weekend', weekday: 'On a weekday evening' }, 'weekday',
      { step: 'in-work', heldBy: { key: 'MEMO-42', title: 'Verify the backup restore on Stage', reason: 'escalated', sentence: 'The backup disk of Stage is full.' },
        plannedBy: null, cards: [card('MEMO-42', 'Verify the backup restore on Stage', '5e-escalated'), card('MEMO-44', 'Restore drill report', '2-ready')] }),
    entry('backup', 'How often is a backup made?', { nightly: 'Every night', hourly: 'Every hour' }, 'nightly',
      { step: 'checked', heldBy: null, plannedBy: null, cards: [card('MEMO-36', 'Join the rebuilt server to the cluster', '6-completed')] }),
    entry('address', 'Do the addresses of the wikis stay the same?', { same: 'Yes, all of them', new: 'No, they get a new domain' }, 'same',
      { step: 'live', heldBy: null, plannedBy: null, cards: [card('MEMO-31', 'Keep the addresses of all wikis', '6-completed', true)] }),
  ];
  return {
    ...base,
    workbench: { ...base.workbench, status: 'decision-pending', state: 'proposed', openDecisionCount: 1, decisionEntries, plannedBy: 'Harper',
      recordedResponses: [{ id: 'readers', selectedOption: 'mail' }, ...decisionEntries].filter(item => item.selectedOption).map(item => ({
        decisionId: item.id, kind: 'single', selectedOptionIds: [item.selectedOption!], comment: null, answeredAt: '2027-01-19T08:00:00Z' })) },
    html: base.html.replace('</body>', `<section data-decision-id="readers" data-decision-kind="single" data-decision-label="How do the readers learn about the move?">
      <h2>How do the readers learn about the move?</h2><label data-option-id="mail"><input type="radio" name="readers" checked>By mail, one week before</label><br>
      <label data-option-id="banner"><input type="radio" name="readers">By a banner</label></section></body>`),
  } as WorkbenchDocument;
}

export function exampleStatus(overrides: Partial<GoalStatus> = {}): GoalStatus {
  return {
    key: 'MEMO-G10', state: 'at-risk', rule: 'at-risk',
    forecast: { milestoneId: 'M2', title: 'Stage runs with verified backup', due: '2027-01-22', openCards: 2, forecastDate: '2027-01-27', late: true },
    continuesWhen: 'M2 is moved, or MEMO-42 and MEMO-44 are accepted.', evaluatedAtUtc: '2027-01-20T08:00:00Z', ...overrides,
  };
}

/** A board card with a direct goal link (AGT-5274); only the fields U3 reads. */
export function exampleCard(key: string, state: string, enteredLaneAt: string, goal: { key: string; milestone?: string | null } | null,
  title = `Card ${key}`): TaskInfo {
  return { id: key.toLowerCase(), taskKey: `/w/${key}::${key.toLowerCase()}`, key, title, state, enteredLaneAt, goal,
    watchPath: '/w', projectName: 'MemoWikis' } as unknown as TaskInfo;
}

/** The goal's cards of the mockup: two on M2, one on M1, one without milestone, one of another goal. */
export function exampleBoard(): GroupedJobs {
  const goal = (milestone?: string) => ({ key: 'MEMO-G10', milestone: milestone ?? null });
  const lanes = { backlog: [] as TaskInfo[], preparation: [], orchestratorPrep: [], ready: [] as TaskInfo[], progress: [], failedPickup: [],
    codeNotComplete: [], autoReview: [], humanReview: [], escalated: [] as TaskInfo[], review: [], completed: [] as TaskInfo[], archive: [] };
  lanes.escalated.push(exampleCard('MEMO-42', '5e-escalated', '2027-01-19T06:00:00Z', goal('M2'), 'Verify the backup restore on Stage'));
  lanes.ready.push(exampleCard('MEMO-44', '2-ready', '2027-01-20T05:00:00Z', goal('M2'), 'Restore drill report'));
  lanes.completed.push(exampleCard('MEMO-36', '6-completed', '2027-01-11T10:00:00Z', goal('M1'), 'Join the rebuilt server to the cluster'));
  lanes.backlog.push(exampleCard('MEMO-39', '0-backlog', '2027-01-13T08:00:00Z', goal(), 'Inventory the MemoWikis cron jobs'));
  lanes.backlog.push(exampleCard('MEMO-50', '0-backlog', '2027-01-13T08:00:00Z', { key: 'MEMO-G11' }, 'Another goal'));
  return lanes as GroupedJobs;
}

export function exampleDecision(overrides: Partial<GoalDecision> = {}): GoalDecision {
  return { id: 'DEC-MEMO-7', question: 'Approve the switch-over window', status: 'open', choice: 'Approve Friday night',
    decidedByKind: 'team-member', atUtc: '2027-01-18T09:00:00Z', ...overrides };
}

/** Newest first, as the decisions route answers: a decided record, an open one, then a hard-limit escalation. */
export function exampleDecisions(): GoalDecision[] {
  return [
    exampleDecision({ id: 'DEC-MEMO-9', question: 'Keep the old host until M4', status: 'decided', choice: 'Keep it', decidedByKind: 'owner', atUtc: '2027-01-19T10:00:00Z' }),
    exampleDecision(),
    exampleDecision({ id: 'DEC-MEMO-8', question: 'Skip the restore drill to meet M2?', choice: 'Hold the hard limit', atUtc: '2027-01-17T09:00:00Z' }),
  ];
}

const JOURNAL_KINDS = ['team-lead-report', 'decision', 'milestone', 'state', 'operator'] as const;

/** `count` journal entries, newest first, one hour apart from `start` backwards (AGT-5290). */
export function exampleJournal(count: number, start = '2027-01-20T08:00:00Z', offset = 0): GoalJournalEntry[] {
  return Array.from({ length: count }, (_, index) => {
    const number = offset + index;
    const kind = JOURNAL_KINDS[number % JOURNAL_KINDS.length];
    const at = new Date(Date.parse(start) - number * 3_600_000).toISOString();
    return {
      id: `${kind}:${number}`, at, kind,
      author: kind === 'team-lead-report' ? 'hosting-lead' : kind === 'decision' ? 'Ada Owner' : 'Studio',
      authorKind: kind === 'team-lead-report' ? 'team-member' : kind === 'decision' ? 'human' : 'studio',
      text: kind === 'team-lead-report' ? `Daily report ${number}: stage backup restore still open, MEMO-42 in review.`
        : kind === 'decision' ? `Move M2 to 22 January: approved` : kind === 'milestone' ? `M2 moved: Stage runs with verified backup`
          : kind === 'state' ? 'proposed -> active' : 'Hosting window confirmed with the provider.',
      refs: kind === 'decision' ? ['DR-17'] : kind === 'milestone' ? ['M2'] : [],
    };
  });
}

export function exampleCostAccount(overrides: Partial<GoalCostAccount> = {}): GoalCostAccount {
  return {
    goalKey: 'MEMO-G10', cards: [{ cardKey: 'MEMO-42', pricedUsd: 31.2 }, { cardKey: 'MEMO-44', pricedUsd: 11.15 }],
    totalPricedUsd: 42.35, unpricedEntryCount: 3,
    freshness: { status: 'complete', asOf: '2027-01-20T07:55:00Z', warning: null }, ...overrides,
  };
}
