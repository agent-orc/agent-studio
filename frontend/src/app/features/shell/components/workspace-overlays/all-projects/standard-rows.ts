import { original, difference, display, type Standard, type Value } from './catalogue';

export interface Field {
  key: string;
  id: string;
  group: string;
  label: string;
  hint: string;
  unit?: string;
  option?: string;
  options?: string[];
}

function field(id: string, group: string, label: string, hint: string, unit?: string, option?: string): Field {
  return { id, key: option && option !== 'enabled' ? id + '-' + option : id, group, label, hint,
    unit, option, options: original[id].options };
}

const start = 'Start of a run';
const fixes = 'Fixes after a finding';
const merge = 'Test and merge';
const tuning = 'Batches, fine tuning';
const live = 'Going live';
const quick = 'Quick changes';

const main = [
  field('briefCheck', 'Brief check', 'Check briefs before a run', 'A model reads the brief when a card enters Ready. If it finds a gap, the card goes back to Preparation.'),
  field('pickupMode', start, 'Ready cards start', 'Decides whether Studio starts a Ready card or waits for you.'),
  field('executionLocation', start, 'Where cards run', 'The group of hosts that may take a card.'),
  field('maxParallelism', start, 'Cards at the same time', 'Most cards of a project that run at once.', 'cards'),
  field('testing', 'Review', 'Testing strategy', 'Decides when all tests run: at night, after the merge or before it.'),
  field('automaticFailureContinuationsEnabled', fixes, 'Fix failures without asking', 'A failed review or integration starts a new round by itself until the rounds are used up.'),
  field('maxDeliveredReviewRounds', fixes, 'Rounds per card', 'After the last round the card waits for you.', 'rounds'),
  field('causeBreakerEnabled', fixes, 'Stop when the same error repeats', 'After repeated attempts or cards with the same cause, Studio stops new attempts.'),
  field('batchGate', merge, 'Test several cards together', 'One full test run checks a group of reviewed cards before they are merged.', '', 'enabled'),
  field('batchGate', merge, 'Most cards in one batch', 'Studio allows 8 at most.', 'cards', 'maximumSize'),
  field('batchGate', merge, 'Longest wait for a batch', 'After this time the batch starts with the cards it has.', 'minutes', 'deadlineMinutes'),
  field('batchGate', tuning, 'Cards that join a batch', 'Documentation or code.', '', 'scope'),
  field('batchGate', tuning, 'Tags that skip the wait', 'Cards with one of these tags do not wait for a batch.', '', 'urgentTags'),
  field('acceptanceRailMayAccept', 'Acceptance', 'Accept finished cards automatically', 'Requires a passing review and verified integration. Project rules and holds still apply.'),
  field('deployClass', live, 'Approval before a deploy', 'Who says yes before a new version goes live.'),
  field('betaReleaseBy', live, 'Who moves Beta to Master', 'Only when all tests of the Beta version are green.'),
  field('holdAutomatic', live, 'Hold all releases', 'Stops every deploy that would start without you.'),
  field('releaseAfterGreenDeploy', live, 'Release waiting cards after a deploy', 'Cards that wait for this version start as soon as production runs it.'),
  field('quickChanges', quick, 'Small changes go live early', 'They go live after a short check. All tests run afterwards.'),
  field('quickScope', quick, 'What counts as small', 'Server changes restart Studio for about one minute.'),
  field('autonomyLevel', 'Orchestrator', 'When a card is not clear', 'What the orchestrator does before the start.'),
  field('waitOnQuotaEnabled', 'Limits', 'Wait for a quota that resets soon', 'Applies when no quota is free.'),
  field('codingEmergencyLimitSeconds', 'Limits', 'Longest run of a card', 'Studio ends the run after this time.', 'minutes'),
  field('dailyUpdateAloud', 'Daily update', 'Read updates aloud', 'The daily update and the morning round. A speech service turns the text into speech.'),
  field('voiceConversation', 'Morning round', 'Talk with a team member', 'Speech and the text of the round go to the speech service.'),
];
export const speechIds = ['dailyUpdateAloud', 'readMorningRoundAloud'];
export const more = 'More settings';
const extra = Object.entries(original).flatMap(([id, info]) =>
  speechIds.includes(id) || main.some(item => item.id === id) ? [] : [{ ...info, id, key: id, group: more }]);
const fields: Field[] = [...main, ...extra];
export const catalogue: Record<string, Field> = Object.fromEntries(fields.map(item => [item.key, item]));
catalogue['readMorningRoundAloud'] = catalogue['dailyUpdateAloud'];

export const shortNames: Record<string, string> = {
  acceptanceRailMayAccept: 'Auto-accept', deployClass: 'Deploy approval', pickupMode: 'Cards start',
  executionLocation: 'Runs on', maxParallelism: 'Cards at once', batchGate: 'Batches', testing: 'Testing',
  causeBreakerEnabled: 'Error stop',
};

export const choices: Record<string, Record<string, string>> = {
  pickupMode: { auto: 'By themselves', manual: 'When I start them', paused: 'Paused' },
  deployClass: { K1: 'K1 · Automatic after checks', K2: 'K2 · Approval after Stage and backup', K3: 'K3 · Owner approval' },
  quickChanges: { off: 'Off', beta: 'Beta only', 'beta-and-master': 'Beta and Master' },
  quickScope: { interface: 'Interface and texts', 'interface-and-server': 'Also small server changes' },
  autonomyLevel: { 0: 'Ask me', 1: 'Cautious', 2: 'Decide clear cases', 3: 'Confident', 4: 'Never ask' },
  testing: { fast: 'Fast', balanced: 'Balanced', strict: 'Strict' },
  'batchGate-scope': { documentation: 'Documentation', code: 'Code' },
  executionLocation: { local: 'Studio computer', 'class:linux': 'Any Linux host' },
};

const compact: Record<string, string> = {
  K1: 'Green check', K2: 'Stage + me', K3: 'Me', auto: 'Auto', manual: 'By hand', paused: 'Paused',
  'class:linux': 'Any Linux', local: 'Studio PC',
};

export function shortValue(value: Value | undefined): string {
  if (value && typeof value === 'object') return display(!!value['enabled']);
  return compact[String(value)] ?? display(value);
}

export function readField(field: Field, value: Value | undefined): string | number | boolean {
  if (field.option && value && typeof value === 'object') {
    if (field.option === 'urgentTags') return (value['urgentTags'] as string[] | null ?? ['urgent']).join(', ');
    if (field.option === 'scope') return value['documentationOnly'] === false || value['scope'] === 'code' ? 'code' : 'documentation';
    return value[field.option] as string | number | boolean ?? '';
  }
  if (field.id === 'codingEmergencyLimitSeconds' && typeof value === 'number') return value / 60;
  return value == null || typeof value === 'object' ? '' : value;
}

export function writeField(field: Field, type: Standard['type'], value: Value, entry: string | boolean): Value {
  if (field.option) {
    const next = { ...value as Record<string, unknown> };
    const text = String(entry);
    if (field.option === 'scope' && 'documentationOnly' in next) next['documentationOnly'] = entry === 'documentation';
    if (field.option === 'urgentTags') next[field.option] = text.split(',').map(tag => tag.trim()).filter(Boolean);
    else if (field.unit) next[field.option] = text === '' ? '' : Number(text);
    else next[field.option] = entry;
    return next;
  }
  if (entry === '') return '';
  if (field.id === 'codingEmergencyLimitSeconds') return Math.round(Number(entry) * 60);
  return type === 'integer' ? Number(entry) : entry;
}

export function formatted(id: string, value: Value | undefined, ...references: (Value | undefined)[]): string {
  if (value == null || typeof value === 'object') return display(value, ...references);
  if (id === 'codingEmergencyLimitSeconds' && typeof value === 'number' && value % 60) return value + ' seconds';
  const unit = catalogue[id]?.unit;
  const amount = unit ? readField(catalogue[id], value) : value;
  const text = choices[id]?.[String(value)] ?? display(amount);
  if (!unit) return text;
  return text + ' ' + (amount === 1 ? unit.slice(0, -1) : unit);
}

export function speechValue(values: (Value | undefined)[]): string {
  return values[0] === values.at(-1) ? formatted(speechIds[0], values[0])
    : 'Daily update ' + formatted(speechIds[0], values[0]) + ' · Morning round ' + formatted(speechIds[1], values[1]);
}

// One switch stores both speech values, so edits of both are one change.
export function changeGroups(ids: string[]): string[][] {
  const speech = speechIds.filter(id => ids.includes(id));
  return ids.flatMap(id => !speech.includes(id) ? [[id]] : id === speech[0] ? [speech] : []);
}

export function transition(id: string, before: Value | undefined, after: Value | undefined): string {
  return id === 'batchGate' ? difference(before, after) : formatted(id, before) + ' → ' + formatted(id, after);
}

export function changeSummary(id: string, before: Value | undefined, after: Value | undefined) {
  const field = catalogue[id];
  if (id !== 'batchGate') return { key: field?.key ?? id, label: field?.label ?? id };
  const changed = fields.filter(f => f.id === id && readField(f, before) !== readField(f, after));
  return { key: changed[0]?.key ?? field.key, label: changed.map(item => item.label).join(', ') || field.label };
}

export function changeLabel(id: string, before: Value | undefined, after: Value | undefined): string {
  return changeSummary(id, before, after).label;
}

export function groupStandards(rows: Standard[]) {
  const groups = new Map<string, Field[]>();
  for (const item of fields) {
    if (!rows.some(row => row.id === item.id || item.id === speechIds[0] && speechIds.includes(row.id))) continue;
    if (!groups.has(item.group)) groups.set(item.group, []);
    groups.get(item.group)!.push(item);
  }
  return Array.from(groups, ([name, items]) => ({ name, items }));
}
