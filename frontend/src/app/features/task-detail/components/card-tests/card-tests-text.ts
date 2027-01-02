import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { formatDurationMinutes } from '../../../../models/duration-format';
import type { CardCheck, CardCheckResult, CardFailedCheck, CardTestKind, CardTestsView } from '../../../../models/card-tests.model';

/** Shown for every value that was not recorded. */
export const MISSING = '–';

const RESULTS: Readonly<Record<CardCheckResult, { tone: StatusTone; label: string }>> = {
  passed: { tone: 'success', label: 'All checks passed' },
  'red-elsewhere': { tone: 'warning', label: 'Red because of another card' },
  'test-failed': { tone: 'danger', label: 'A test failed' },
  'could-not-run': { tone: 'neutral', label: 'The check could not run' },
};

const REPEATS: Readonly<Record<CardFailedCheck['repeat'], { tone: StatusTone; label: string }>> = {
  passed: { tone: 'success', label: 'Passed in the repeats' },
  failed: { tone: 'danger', label: 'Failed again in the repeats' },
  'not-repeated': { tone: 'neutral', label: 'Not repeated' },
  unknown: { tone: 'neutral', label: 'No repeat result recorded' },
};

export const KIND_LABELS: Readonly<Record<CardTestKind, string>> = {
  server: 'Server', interface: 'Interface', browser: 'Browser', scripts: 'Scripts',
};

export const resultText = (result: CardCheckResult | null) => (result ? RESULTS[result] : null);
export const repeatText = (repeat: CardFailedCheck['repeat']) => REPEATS[repeat];

export function checksText(check: Pick<CardCheck, 'passed' | 'failed'>): string {
  if (check.passed === null) return MISSING;
  return check.failed ? `${check.passed} passed, ${check.failed} failed` : `${check.passed} passed`;
}

export function durationText(seconds: number | null): string {
  if (seconds === null) return MISSING;
  return seconds < 60 ? `${Math.round(seconds)} s` : formatDurationMinutes(seconds / 60);
}

/** `Keeps_its_items` reads as `Keeps its items`. */
export const readableName = (name: string) => name.replaceAll('_', ' ').trim();

export function splitPath(path: string): { name: string; folder: string } {
  const at = path.lastIndexOf('/') + 1;
  return { name: path.slice(at), folder: path.slice(0, at) };
}

/** Why a card has no test files or coverage to show; null when it has a readable delivery. */
export function missingDelivery(view: Pick<CardTestsView, 'delivery'>): string | null {
  if (view.delivery === 'none') return 'This card has no delivery yet.';
  return view.delivery === 'unavailable' ? 'The commits of this card are no longer in the repository.' : null;
}
