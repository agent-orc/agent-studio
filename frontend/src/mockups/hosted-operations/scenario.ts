export const projects = [
  { id: 'memowikis', name: 'MemoWikis', repository: 'memo/wikis', agents: false, environments: ['production', 'staging'] },
  { id: 'field-notes', name: 'Field Notes', repository: 'field/notes', agents: false, environments: ['production'] },
  { id: 'agt', name: 'AGT', repository: 'studio/agent-taskboard', agents: true, environments: [] },
] as const;

export const windows = [
  { id: '1h', label: '1 hour', start: '13:00', end: '14:00' },
  { id: '6h', label: '6 hours', start: '08:00', end: '14:00' },
] as const;

export const captureDate = '10 Dec 2026';
export const captureEnd = '14:00 UTC';
export const releaseTime = '13:18';
export const releaseMinute = 798;

export interface Journey {
  readonly name: string;
  readonly requests: number;
  readonly errors: number;
  readonly p95: number;
  readonly trend: readonly number[];
}

const recent = [
  { name: 'Reads', requests: 12480, errors: 0, p95: 155, trend: [143, 148, 153, 145, 151, 156, 149, 150, 146, 152, 155] },
  { name: 'Edits', requests: 640, errors: 1, p95: 340, trend: [313, 315, 327, 321, 332, 340, 335, 330, 331, 337, 339] },
  { name: 'Searches', requests: 3240, errors: 263, p95: 1840, trend: [212, 219, 228, 223, 880, 1730, 2040, 1850, 1840, 1750, 1820] },
] as const satisfies readonly Journey[];

export const journeys = {
  '1h': recent,
  '6h': [
    { ...recent[0], requests: 63200, p95: 158, trend: [145, 149, 143, 153, 151, ...recent[0].trend] },
    { ...recent[1], requests: 3520, errors: 5, p95: 338, trend: [318, 325, 315, 322, 319, ...recent[1].trend] },
    { ...recent[2], requests: 18040, errors: 275, p95: 1480, trend: [205, 211, 199, 215, 217, ...recent[2].trend] },
  ],
} satisfies Record<string, readonly Journey[]>;

export const fieldJourneys: Record<string, readonly Journey[]> = {
  '1h': [{ name: 'Page views', requests: 924, errors: 0, p95: 112, trend: [104, 109, 105, 112, 111, 108, 112, 109, 102, 113, 108] }],
  '6h': [{ name: 'Page views', requests: 6205, errors: 0, p95: 118, trend: [108, 116, 113, 115, 108, 104, 109, 105, 112, 111, 108, 112, 109, 102, 113, 108] }],
};

export const sampleMinutes = {
  '1h': [780, 786, 792, 798, 804, 810, 816, 822, 828, 834, 840],
  '6h': [480, 540, 600, 660, 720, 780, 786, 792, 798, 804, 810, 816, 822, 828, 834, 840],
};

export interface Replica {
  readonly id: string;
  readonly service: string;
  readonly host: string;
  readonly used: number;
  readonly available: number;
  readonly traffic: number;
  readonly memory: number;
  readonly memoryLimit: number;
  readonly storage: number | null;
}

export const memoReplicas: readonly Replica[] = [
  { id: 'web-01', service: 'Web', host: 'runtime-a', used: 0.63, available: 2, traffic: 66, memory: 1.15, memoryLimit: 2, storage: null },
  { id: 'search-01', service: 'Search', host: 'runtime-a', used: 0.44, available: 2, traffic: 18, memory: 1.2, memoryLimit: 3, storage: 8 },
  { id: 'search-02', service: 'Search', host: 'runtime-b', used: 1.94, available: 2, traffic: 16, memory: 2.4, memoryLimit: 3, storage: 8 },
  { id: 'postgres-01', service: 'Database', host: 'runtime-b', used: 0.81, available: 2, traffic: 0, memory: 3, memoryLimit: 4, storage: 46 },
  { id: 'system', service: 'Unattributed', host: 'runtime-b', used: 0.28, available: 1, traffic: 0, memory: 0.42, memoryLimit: 1, storage: null },
];

export const fieldReplicas: readonly Replica[] = [
  { id: 'notes-web-01', service: 'Web', host: 'notes-runtime-a', used: 0.25, available: 1, traffic: 100, memory: 0.3, memoryLimit: 1, storage: null },
];

interface Build {
  readonly id: string;
  readonly revision: string;
  readonly package: string;
  readonly digest: string;
  readonly tests: string;
  readonly review: string;
  readonly queue: string;
}

export const builds: Record<string, Build> = {
  'mw-613': { id: 'mw-613', revision: '6a8b7d1', package: 'memo-wiki:2.7.3', digest: 'sha256:4e13d11be79f…', tests: '214 passed · 2 min 41 s', review: 'Approved by Web Platform · 12:41 UTC', queue: '1 min 08 s' },
  'mw-614': { id: 'mw-614', revision: '9d41c2e', package: 'memo-wiki:2.7.4', digest: 'sha256:b72aed9510b7…', tests: '216 passed · 2 min 52 s', review: 'Approved by Web Platform · 12:58 UTC', queue: '42 s' },
  'mw-615': { id: 'mw-615', revision: 'c81df73', package: 'memo-wiki:2.7.5', digest: 'sha256:01b45a2384e1…', tests: '219 passed · 2 min 55 s', review: 'Approved by Web Platform · 13:30 UTC', queue: '34 s' },
  'fn-034': { id: 'fn-034', revision: 'ab57d20', package: 'field-notes:1.6.1', digest: 'sha256:ba75b158e24d…', tests: '42 passed · 38 s', review: 'Approved by Field Notes · 11:41 UTC', queue: '10 s' },
  'agt-812': { id: 'agt-812', revision: '5ace12f', package: 'agent-studio:1.42.0', digest: 'sha256:31c1f52465b0…', tests: '382 passed · 4 min 02 s', review: 'Approved by Studio Maintainers · 13:16 UTC', queue: '2 min 10 s' },
};

export const records = {
  memowikis: {
    builds: ['mw-614', 'mw-615', 'mw-613'],
    releases: [
      { version: '2.7.4', build: 'mw-614', staging: 'Passed at 13:07 UTC', approval: 'Approved by R. Keller at 13:14 UTC', rollback: '2.7.3' },
      { version: '2.7.5', build: 'mw-615', staging: 'Passed at 13:35 UTC', approval: 'Approved by R. Keller at 13:38 UTC', rollback: '2.7.4' },
      { version: '2.7.3', build: 'mw-613', staging: 'Passed at 12:49 UTC', approval: 'Approved by Web Platform at 12:53 UTC', rollback: '' },
    ],
    attempts: [
      { id: 'deploy-883', version: '2.7.5', environment: 'production', time: '13:42 UTC', result: 'Failed health check before traffic switch', serving: '2.7.4' },
      { id: 'deploy-882', version: '2.7.4', environment: 'production', time: '13:18 UTC', result: 'Succeeded · traffic switched', serving: '2.7.4' },
      { id: 'deploy-881', version: '2.7.5', environment: 'staging', time: '13:35 UTC', result: 'Succeeded · smoke checks passed', serving: '2.7.5' },
      { id: 'deploy-880', version: '2.7.4', environment: 'staging', time: '13:07 UTC', result: 'Succeeded · smoke checks passed', serving: '2.7.4' },
    ],
  },
  'field-notes': {
    builds: ['fn-034'],
    releases: [{ version: '1.6.1', build: 'fn-034', staging: 'Preview passed at 11:44 UTC', approval: 'Approved by Field Notes at 11:48 UTC', rollback: '' }],
    attempts: [{ id: 'deploy-fn34', version: '1.6.1', environment: 'production', time: '11:52 UTC', result: 'Succeeded · traffic switched', serving: '1.6.1' }],
  },
  agt: { builds: ['agt-812'], releases: [], attempts: [] },
} as const;

export const backupScope = [
  { id: 'DB-221', name: 'Database', detail: 'PostgreSQL snapshot and WAL through 13:52 UTC', size: '46 GiB' },
  { id: 'OBJ-221', name: 'Attachments', detail: 'Object manifest and versions through 13:52 UTC', size: '18 GiB' },
  { id: 'CFG-221', name: 'Required configuration', detail: 'Deployment manifest, settings and secret references', size: '24 KiB' },
];

export function totalCpu(rows: readonly Replica[]): number {
  return rows.reduce((total, row) => total + row.used, 0);
}

export function allocation(rows: readonly Replica[]): number {
  return rows.reduce((total, row) => total + row.available, 0);
}
