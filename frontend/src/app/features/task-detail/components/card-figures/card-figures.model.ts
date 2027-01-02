import type { CardFileKind, CardFiguresView } from '../../../../models/card-figures.model';
import type { TaskDetailPane } from '../../../../core/navigation/task-detail-pane';
import { usd } from '../card-insights/card-cost.util';
import { PHASES, spanText } from '../card-insights/card-time.util';
import { KIND_LABELS, MISSING, missingDelivery, resultText } from '../card-tests/card-tests-text';
import { formatDayTime } from '../../../../services/format.util';

interface CardFigureBar {
  label: string;
  value: string;
  /** Length in percent of the track. */
  share: number;
  /** `work` in blue, `second` in its light step, `waiting` in grey. */
  tone: 'work' | 'second' | 'waiting';
}

export interface CardFigureTile {
  id: 'code' | 'tests' | 'coverage' | 'delivery' | 'cost' | 'time';
  label: string;
  /** The tab that holds the same figure. */
  pane: TaskDetailPane;
  figure: string;
  /** One short line below the figure, or the reason why there is none. */
  line: string;
  bars: CardFigureBar[];
}

type Shown = Pick<CardFigureTile, 'figure' | 'line'> & { bars?: CardFigureBar[] };

const COUNT = new Intl.NumberFormat('en-US');
const FILE_KINDS: Readonly<Record<CardFileKind, string>> = { interface: 'Interface', server: 'Server', tests: 'Tests', other: 'Other' };
const none = (line: string): Shown => ({ figure: MISSING, line });
const plural = (count: number, one: string, many = one + 's') => `${COUNT.format(count)} ${count === 1 ? one : many}`;
const part = (value: number, total: number) => total > 0 ? value / total * 100 : 0;
/** The same rounding as the coverage table of the Tests tab. */
const percent = (covered: number, lines: number) => `${(part(covered, lines)).toFixed(1).replace(/\.0$/, '')} %`;

/** The six tiles of Overview. `figures` is null until they are read; `failed` says that the read ended without them. */
export function cardFigureTiles(figures: CardFiguresView | null, failed: boolean, model: string): CardFigureTile[] {
  const waits = none(failed ? 'The figures could not be read' : 'Loading…');
  const shown = (from: (view: CardFiguresView) => Shown): Shown => figures ? from(figures) : waits;
  const tile = (id: CardFigureTile['id'], label: string, pane: TaskDetailPane, view: Shown): CardFigureTile =>
    ({ id, label, pane, bars: [], ...view });
  return [
    tile('code', 'Code', 'code', shown(codeFigure)),
    tile('tests', 'Tests', 'tests', shown(testsFigure)),
    tile('coverage', 'Test coverage', 'tests', shown(coverageFigure)),
    tile('delivery', 'Delivery', 'delivery', shown(deliveryFigure)),
    tile('cost', 'Cost', 'cost', shown(view => costFigure(view, model))),
    tile('time', 'Time', 'activity', shown(timeFigure)),
  ];
}

/** Git facts are still read, so an empty figure is not known to be empty. */
const reading = none('Reading the repository…');

function codeFigure({ code, state }: CardFiguresView): Shown {
  if (!code) return state === 'warming' ? reading : none('No files changed yet');
  return {
    figure: plural(code.files, 'file'), line: `+${COUNT.format(code.added)} −${COUNT.format(code.removed)} lines`,
    bars: code.kinds.map(item => ({ label: FILE_KINDS[item.kind], value: COUNT.format(item.files), share: part(item.files, code.files),
      tone: item.kind === 'tests' || item.kind === 'other' ? 'second' : 'work' })),
  };
}

function testsFigure({ tests, state }: CardFiguresView): Shown {
  if (!tests) return state === 'warming' ? reading : none('No tests are known');
  if (tests.newTests === null) return none(missingDelivery(tests) ?? 'The delivery could not be read');
  const result = resultText(tests.check?.result ?? null)?.label;
  const where = tests.check?.branch ? `on ${tests.check.branch}` : `in round ${tests.check?.round}`;
  return {
    figure: plural(tests.newTests, 'new test'),
    line: !tests.check ? 'Not checked yet' : result ? `${result} ${where}` : `No result recorded ${where}`,
    bars: tests.kinds.map(item => ({ label: KIND_LABELS[item.kind], value: COUNT.format(item.newTests), share: part(item.newTests, tests.newTests!), tone: 'work' })),
  };
}

function coverageFigure({ coverage, tests, state }: CardFiguresView): Shown {
  if (!coverage) return state === 'warming' ? reading : none('No coverage is known');
  if (!coverage.measured) return none('This project measures no coverage');
  if (coverage.lines === 0) return none((tests && missingDelivery(tests)) ?? 'No changed file is measured');
  return {
    figure: percent(coverage.coveredLines, coverage.lines), line: `of the lines in ${plural(coverage.files, 'changed file')}`,
    bars: coverage.kinds.map(item => ({ label: FILE_KINDS[item.kind], value: percent(item.coveredLines, item.lines),
      share: part(item.coveredLines, item.lines), tone: 'work' })),
  };
}

function deliveryFigure({ delivery }: CardFiguresView): Shown {
  const since = delivery.since ? `since ${formatDayTime(delivery.since)}` : 'time not recorded';
  const stops = delivery.stops > 0 ? `, ${plural(delivery.stops, 'stopped merge')}` : '';
  switch (delivery.state) {
    case 'live': return { figure: 'Live', line: since + stops };
    case 'merged': return { figure: `On ${delivery.branch}`, line: `${since}${delivery.deploys ? ', live with the next deploy' : ''}${stops}` };
    case 'delivered': return { figure: 'Delivered',
      line: (delivery.nothingToMerge ? `${since}, nothing to merge` : `${since}, not on ${delivery.branch} yet`) + stops };
    default: return none('Nothing delivered yet' + stops);
  }
}

function costFigure({ cost }: CardFiguresView, model: string): Shown {
  if (!cost) return none('Not shown for your role');
  if (cost.costUsd === null) return none(cost.started ? 'No usage is recorded' : 'Not started yet');
  const total = cost.costUsd;
  // Bars add up to the figure: what does not fit stands in the last one.
  const [first, second, third, ...more] = cost.runs;
  const other = cost.otherUsd + more.reduce((sum, run) => sum + run, 0);
  const bars = ([['Build', first, 'work'], ['Repair 1', second, 'second'], ['Repair 2', third, 'second'],
    [more.length > 0 ? 'Reviews, more repairs' : 'Reviews, other', other || undefined, 'second']] as const)
    .filter(([, value]) => value !== undefined)
    .map(([label, value, tone]) => ({ label, value: usd(value!), share: part(value!, total), tone }));
  return { figure: usd(total), line: cost.complete ? model || 'Model not recorded' : 'At least: one model has no price', bars };
}

function timeFigure({ time }: CardFiguresView): Shown {
  if (!time) return none('It was never in Ready');
  const seconds = (phase: string) => time.totals.find(total => total.phase === phase)?.seconds ?? 0;
  const order = ['waiting', 'building', 'review', 'waits-for-you'] as const;
  return {
    figure: spanText(time.seconds), line: time.open ? 'since it was ready' : 'from ready to accepted',
    bars: order.map(phase => ({ label: PHASES.find(row => row.phase === phase)!.label, value: spanText(seconds(phase)),
      share: part(seconds(phase), time.seconds), tone: phase === 'building' ? 'work' : phase === 'review' ? 'second' : 'waiting' })),
  };
}
