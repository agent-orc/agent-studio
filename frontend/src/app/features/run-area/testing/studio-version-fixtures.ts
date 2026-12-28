import type { RunDeployRecord, RunDeployStep, StudioInstance, StudioVersionSnapshot } from '../models/run-sources';

/**
 * AGT-5538: answers of the routes the Studio version page reads, in the shapes
 * of StudioVersionStartEndpoints, DeployRecord and InstanceDeployView. The
 * clock of every fixture is 28 December 2026, 12:42 UTC (13:42 in Berlin).
 */
export const STUDIO_NOW = '2026-12-28T12:42:00Z';
export const LIVE_COMMIT = '4c1e07ab2'.padEnd(40, '1');
export const NEXT_COMMIT = '9d03be5f1'.padEnd(40, '2');
const OLD_COMMIT = 'b7720e9ac'.padEnd(40, '3');
const STOPPED_COMMIT = 'e81a43d07'.padEnd(40, '4');

const TEXTS: readonly (readonly [string, string])[] = [
  ['AGT-5467', 'An approval says in one sentence what will happen'],
  ['AGT-5458', 'The team chart shows who reports to whom without lines through the cards'],
  ['AGT-5459', 'Project settings have tabs, with one row per setting'],
  ['AGT-5482', 'You can set how many Claude runs work at once across all hosts'],
  ['AGT-5490', 'A failed upload of a picture names the file'],
  ['AGT-5493', 'The board keeps its filter after a restart'],
];
const NEXT_CARDS = TEXTS.map(([key]) => key);

const at = (clock: string) => `2026-12-28T${clock}:00Z`;
const step = (name: string, from: string, to: string | null, outcome = 'succeeded', note: string | null = null): RunDeployStep =>
  ({ name, startedAtUtc: at(from), endedAtUtc: to && at(to), outcome, note });

/** The steps of a closed record of the whole chain, as studio-deploy writes them. */
function chainSteps(): RunDeployStep[] {
  return [
    step('Builds', '07:00', '07:07'), step('Full verification', '07:07', '07:21'), step('Review image', '07:21', '07:24'),
    step('Runtime compatibility catalog before the switch', '07:24', '07:25'), step('Switch window', '07:25', '07:40'),
    step('Idle integration lane', '07:40', '07:43'), step('Preflight on production data', '07:43', '07:45'),
    step('Compose override', '07:45', '07:46'), step('Server switch', '07:46', '08:24'),
    step('Agent host install', '08:24', '08:26'), step('Review host rollout', '08:26', '09:26'),
    step('Before the switch: Board and one card', '07:25', '07:26'),
    step('After the switch: Board and one card', '07:47', '07:54'), step('Watch: Board and one card', '07:54', '08:24'),
  ];
}

export function record(change: Partial<RunDeployRecord> = {}): RunDeployRecord {
  return {
    id: 'deploy-20261228T070000Z-4c1e07ab2-aa', startedAtUtc: at('07:00'), endedAtUtc: at('09:26'), fromCommit: OLD_COMMIT,
    toCommit: LIVE_COMMIT, version: '0.9.61', outcome: 'succeeded', outageSeconds: 51, steps: chainSteps(),
    cardsShipped: ['AGT-5401'], cardsInRange: ['AGT-5401', 'AGT-5402', 'AGT-5403'], cardRangeDetail: null, note: null,
    responsible: 'release-manager', project: null, environmentId: null, ...change,
  };
}

const EARLIER: readonly RunDeployRecord[] = [
  record(),
  record({ id: 'deploy-0', startedAtUtc: '2026-12-27T16:40:00Z', endedAtUtc: '2026-12-27T17:41:00Z', toCommit: OLD_COMMIT, fromCommit: STOPPED_COMMIT, version: '0.9.60', outageSeconds: 58, steps: [] }),
  record({ id: 'deploy-stopped', startedAtUtc: '2026-12-26T14:22:00Z', endedAtUtc: '2026-12-26T14:58:00Z', toCommit: STOPPED_COMMIT, version: '0.9.58', outcome: 'stopped-before-switch', outageSeconds: null,
    steps: [{ name: 'Builds', startedAtUtc: '2026-12-26T14:22:00Z', endedAtUtc: '2026-12-26T14:30:00Z', outcome: 'succeeded' },
      { name: 'Full verification', startedAtUtc: '2026-12-26T14:30:00Z', endedAtUtc: '2026-12-26T14:58:00Z', outcome: 'failed', note: 'verification red: 2 tests failed' }] }),
];

/** The server went back during the watch of a prepared version. */
export function wentBackRecord(): RunDeployRecord {
  return record({
    id: 'deploy-back', startedAtUtc: at('11:50'), endedAtUtc: at('12:33'), fromCommit: LIVE_COMMIT, toCommit: NEXT_COMMIT, version: '0.9.62',
    outcome: 'rolled-back', outageSeconds: 108, cardsShipped: [], cardsInRange: NEXT_CARDS,
    note: 'The server went back. One claim and one push in the test project failed: the push was refused. The check passes on the old version. The version is excluded: /var/lib/x',
    steps: [
      step('Builds', '11:50', '11:51'), step('Switch window', '11:51', '12:08'), step('Idle integration lane', '12:08', '12:09'),
      step('Compose override', '12:09', '12:10'), step('Server switch', '12:10', '12:33', 'failed', 'The server went back.'),
      step('After the switch: One claim and one push in the test project', '12:12', '12:18'),
      step('Watch: One claim and one push in the test project', '12:18', '12:30', 'failed', '6 runs, 2 failed'),
    ],
  });
}

export interface StudioScenario {
  readonly version: StudioVersionSnapshot;
  readonly records: readonly RunDeployRecord[];
  readonly instance: StudioInstance;
}

export function snapshot(change: Partial<StudioVersionSnapshot> = {}, hold: Partial<StudioVersionSnapshot['settings']['hold']> = {}): StudioVersionSnapshot {
  return {
    settings: { hold: { on: false, by: null, byName: null, atUtc: null, reason: null, offAtUtc: null, ...hold }, refused: [], versionsPerDay: 3,
      distanceHours: 3, quietFrom: '21:00', quietUntil: '07:00', timeZone: 'Europe/Berlin' },
    next: null, decision: null, canWrite: true, ...change,
  };
}

export function nextVersion(change: Partial<NonNullable<StudioVersionSnapshot['next']>> = {}): NonNullable<StudioVersionSnapshot['next']> {
  return {
    commit: NEXT_COMMIT, liveCommit: LIVE_COMMIT, version: '0.9.62', attempt: 'prepare-20261228T110000Z-9d03be5f1-0a1b2c3d', ownerFacts: [],
    cards: NEXT_CARDS, cardsDetail: null, askedAtUtc: at('12:40'), start: null, ...change,
  };
}

export function instance(run: StudioInstance['latestRun'] = null): StudioInstance {
  return {
    live: { version: '0.9.61', commitSha: LIVE_COMMIT, liveSinceUtc: at('07:46'), cards: [] }, latestRun: run,
    notLiveYet: TEXTS.map(([key, title], index) => ({ key, title, landedCommit: index < 5 ? OLD_COMMIT : NEXT_COMMIT })), developCommit: NEXT_COMMIT,
  };
}

export function runningRun(): NonNullable<StudioInstance['latestRun']> {
  const run = (name: string, from: string, to: string | null, state = 'succeeded') =>
    ({ name, state, startedAtUtc: at(from), finishedAtUtc: to && at(to), message: null });
  return {
    id: 'deploy-running', version: '0.9.62', targetCommit: NEXT_COMMIT, state: 'running', startedAtUtc: at('12:24'), finishedAtUtc: null,
    lastReportAtUtc: at('12:41'), fromVersionRoute: false, message: null,
    steps: [run('builds', '12:24', '12:31'), run('verification', '12:31', null, 'running')],
  };
}

const OWNER_FACTS = [{ rule: 'stored-data', subject: 'TaskServerStore', old: 49, new: 50 }];

/** The states the card names. `running` is a whole chain that Studio was not asked about; its run reports name the version. */
export const STUDIO_SCENARIOS = {
  running: { version: snapshot(), records: EARLIER, instance: instance(runningRun()) },
  hold: {
    version: snapshot({ next: nextVersion(), decision: { result: 'wait', reason: 'hold', earliestUtc: null, facts: [] } },
      { on: true, by: 'human:owner', byName: 'Robin Owner', atUtc: at('12:20'), reason: 'Demo at 15:00' }),
    records: EARLIER, instance: instance(),
  },
  owner: {
    version: snapshot({ next: nextVersion({ ownerFacts: OWNER_FACTS }), decision: { result: 'needs-owner', reason: null, earliestUtc: null, facts: OWNER_FACTS } }),
    records: EARLIER, instance: instance(),
  },
  'went-back': {
    version: snapshot({ next: nextVersion({ askedAtUtc: at('11:51') }), decision: { result: 'wait', reason: 'distance', earliestUtc: at('15:10'), facts: [] } }),
    records: [wentBackRecord(), ...EARLIER], instance: instance(),
  },
  nothing: { version: snapshot(), records: EARLIER, instance: instance() },
  'no-check-result': {
    version: snapshot(), instance: instance(),
    records: [record({ id: 'deploy-none', startedAtUtc: at('10:00'), endedAtUtc: at('11:50'), toCommit: NEXT_COMMIT, fromCommit: LIVE_COMMIT, version: '0.9.62', outcome: 'stopped-before-switch',
      outageSeconds: null, cardsInRange: NEXT_CARDS, steps: [step('Builds', '10:00', '10:07'), step('Full verification', '10:07', '11:50', 'failed', 'verification has no result: the gate host did not answer')] }), ...EARLIER],
  },
} satisfies Record<string, StudioScenario>;
