import type { QuotaForecast } from './quota-history.model';

interface CodexHost {
  hostname: string;
  displayName: string;
  override: number | null;
  limitInForce: number | null;
  source: 'host' | 'all' | 'host-variable' | 'recommended';
  validSignIns: number | null;
  placesInUse: number | null;
  hostSlotsInForce: number | null;
  runsAtMost: number | null;
  needsUpdate?: boolean;
  state: 'applied' | 'pending' | 'offline';
}

export interface CodexSettings {
  limit: number | null;
  recommended: number;
  minLimit: number;
  maxLimit: number;
  canChange: boolean;
  version: number;
  hosts: CodexHost[];
}

export interface CodexChoice {
  limit: number | null;
  hosts: Record<string, number>;
}

export function storedChoice(settings: CodexSettings): CodexChoice {
  const hosts = Object.fromEntries(settings.hosts.filter(host => host.override != null)
    .map(host => [host.hostname, host.override!]));
  return { limit: settings.limit, hosts };
}

export function limitOptions(settings: CodexSettings) {
  return Array.from({ length: settings.maxLimit - settings.minLimit + 1 }, (_, index) => {
    const value = settings.minLimit + index;
    return { value, label: String(value) };
  });
}

export function capacity(signIns: number | null, limit: number | null, slots: number | null) {
  const places = signIns == null || limit == null ? null : signIns * limit;
  const runs = places == null || slots == null ? null : Math.min(places, slots);
  return { places, slots, runs };
}

export function totals(rows: readonly { runs: number | null }[]) {
  const missing = rows.filter(row => row.runs === null).length;
  return { count: rows.length - missing, missing, runs: rows.reduce((sum, row) => sum + (row.runs ?? 0), 0) };
}

export function weeklyEstimate(forecast: QuotaForecast | undefined, inUse: number | null, cards: number) {
  const rate = forecast?.ratePctPerHour;
  const used = forecast?.currentPct;
  if (rate == null || rate <= 0 || used == null || inUse == null || inUse <= 0 || cards <= 0) return null;
  const perHour = rate / inUse * cards;
  return { perHour, hours: Math.max(0, 100 - used) / perHour };
}
