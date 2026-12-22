import type { GoalStatus, GoalView } from '../../../models/project-goals.model';

const created = { at: '2026-12-21T09:00:00Z', actor: 'Operator', reason: 'Owner decision E9.', from: null, to: 'proposed' };

/** The MemoWikis migration of the goal-page mockup (prototypes/goal-page/v1), shortened to what U1 and U2 read. */
export function exampleGoal(overrides: Partial<GoalView> = {}): GoalView {
  return {
    key: 'MEMO-G10', type: 'outcome', title: 'MemoWikis migration', state: 'active', owner: 'deployment-and-hosting',
    ownerName: 'Deployment and hosting', contributors: [], measure: 'MemoWikis serves from the hosting cluster',
    targetDate: '2027-02-19', health: null, heldAs: null, check: null, threshold: null, consequence: null, reviewDate: null,
    rank: null, hardLimit: false, continuesOutcome: null, history: [created], lastStateChange: created, documents: [],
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

export function exampleStatus(overrides: Partial<GoalStatus> = {}): GoalStatus {
  return {
    key: 'MEMO-G10', state: 'at-risk', rule: 'at-risk',
    forecast: { milestoneId: 'M2', title: 'Stage runs with verified backup', due: '2027-01-22', openCards: 2, forecastDate: '2027-01-27', late: true },
    continuesWhen: 'M2 is moved, or MEMO-42 and MEMO-44 are accepted.', evaluatedAtUtc: '2027-01-20T08:00:00Z', ...overrides,
  };
}
