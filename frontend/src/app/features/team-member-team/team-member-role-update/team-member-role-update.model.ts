import { formatNumber } from '@angular/common';

/** A field of a newer Agent role revision that waits for the Owner, with both values. */
export interface TeamMemberRoleField { field: string; from?: unknown; to?: unknown }

/** Studio's own word for the change after "Asks for"; "higher" and "lower" follow the numbers. */
const AMOUNTS: Partial<Record<string, readonly [name: string, unit: string]>> = {
  'budget.tokensPerWeek': ['weekly budget', ' tokens'],
  'budget.sessionsPerWeek': ['number of sessions per week', ''],
  'budget.proposalsPerWeek': ['number of proposals per week', ''],
  'budget.draftCardsPerWeek': ['number of draft cards per week', ''],
  'budget.investigationsPerWeek': ['number of investigations per week', ''],
  'budget.minutesPerSession': ['time limit per session', ' minutes'],
  'attributes.thoroughness': ['thoroughness', ''],
  'attributes.signalThreshold': ['signal threshold', ''],
};

/** The texts for an added and a removed entry of a list. */
const LISTS: Partial<Record<string, readonly [added: string, removed: string]>> = {
  operations: ['Asks for new rights', 'Gives up rights'],
  'scope.areas': ['Asks for a wider scope', 'Leaves these areas'],
  'scope.projects': ['Asks for more projects', 'Leaves these projects'],
  'scope.hosts': ['Asks for more hosts', 'Leaves these hosts'],
  'scope.excludedPaths': ['No longer reads these paths', 'Asks to read excluded paths'],
  skills: ['Asks for new skills', 'Drops skills'],
  requiredCapabilities: ['Needs more from its host', 'Needs less from its host'],
};

const LEVELS: Partial<Record<string, readonly [name: string, levels: readonly string[]]>> = {
  'attributes.autonomy': ['level of autonomy', ['A0', 'A1', 'A2']],
  'attributes.riskAppetite': ['risk appetite', ['low', 'medium', 'high']],
};

const RIGHTS: Partial<Record<string, string>> = {
  'observe': 'read the workspace',
  'team-member.item.publish': 'publish findings',
  'team-member.report.publish': 'publish reports',
  'goal.draft': 'draft goals',
  'team-member.proposal.draft': 'draft proposals',
  'team-member.decision.request': 'request decisions',
  'team-member.proposal.accept': 'accept proposals',
  'team-member.importance.adjust': 'change the importance of items',
  'team-member.budget.rebalance': 'move budget between members',
  'team-member.pause': 'pause members',
  'card.requeue': 'requeue cards',
  'card.plan': 'plan cards',
  'design.rule.change': 'change design rules',
  'design.review.ui': 'review the interface',
};
const AUTONOMY: Partial<Record<string, string>> = { A0: 'observe', A1: 'propose', A2: 'decide' };

/** One or more plain sentences per field, for example "Asks for a higher weekly budget: 40,000 to 60,000 tokens". */
export function roleFieldSentences(change: TeamMemberRoleField, locale: string): string[] {
  const { field, from, to } = change;
  if (field === 'settings') return ['Your settings for this member no longer fit the revision'];
  if (field === 'startsActive') return [to ? 'Asks to start without a shadow period' : 'Starts in a shadow period'];
  if (field === 'attributes.focus') return ['Changes how the member weighs its focus'];
  const skillKind = /^skills\.(.+)\.kind$/.exec(field);
  if (skillKind) return [`Changes the kind of the skill ${skillKind[1]}: ${String(from)} to ${String(to)}`];

  const amount = AMOUNTS[field];
  if (amount && typeof from === 'number' && typeof to === 'number') {
    return [`Asks for a ${to > from ? 'higher' : 'lower'} ${amount[0]}: ${formatNumber(from, locale)} to ${formatNumber(to, locale)}${amount[1]}`];
  }
  const level = LEVELS[field];
  if (level && typeof from === 'string' && typeof to === 'string') {
    const higher = level[1].indexOf(to) > level[1].indexOf(from);
    return [`Asks for a ${higher ? 'higher' : 'lower'} ${level[0]}: ${AUTONOMY[from] ?? from} to ${AUTONOMY[to] ?? to}`];
  }
  if ((Array.isArray(from) || Array.isArray(to)) && isList(from) && isList(to)) return listSentences(field, from ?? [], to ?? []);
  const name = roleFieldName(field);
  if (isPlain(from) && isPlain(to)) return [`Changes the ${name}: ${plain(from)} to ${plain(to)}`];
  return [`Changes the ${name}`];
}

/** The name of a changed field in running text, for example "charter" or "version of the skill quality-review". */
export function roleFieldName(field: string): string {
  const version = /^skills\.(.+)\.version$/.exec(field);
  if (version) return `version of the skill ${version[1]}`;
  return AMOUNTS[field]?.[0] ?? LEVELS[field]?.[0]
    ?? field.split('.').map(part => part.replace(/-/g, ' ').replace(/([a-z])([A-Z])/g, '$1 $2').toLowerCase()).join(' ');
}

function listSentences(field: string, from: readonly string[], to: readonly string[]): string[] {
  const name = roleFieldName(field);
  const [added, removed] = LISTS[field] ?? [`Adds to the ${name}`, `Removes from the ${name}`];
  const names = (values: readonly string[]) => values
    .map(value => field === 'operations' ? RIGHTS[value] ?? value : value === '*' ? 'all' : value).join(', ');
  const plus = to.filter(value => !from.includes(value));
  const minus = from.filter(value => !to.includes(value));
  const sentences = [
    ...(plus.length ? [`${added}: ${names(plus)}`] : []),
    ...(minus.length ? [`${removed}: ${names(minus)}`] : []),
  ];
  return sentences.length ? sentences : [`Changes the order of the ${name}`];
}

const isList = (value: unknown): value is string[] | null | undefined =>
  value == null || (Array.isArray(value) && value.every(entry => typeof entry === 'string'));
const isPlain = (value: unknown) => value == null || ['string', 'number', 'boolean'].includes(typeof value);
const plain = (value: unknown) => value == null ? 'none' : value === true ? 'yes' : value === false ? 'no' : String(value);
