/** Wire shape of GET /api/system/host-recovery (AGT-5350). */
interface StudioOutageRecord {
  id: string;
  watcherHost: string;
  healthUrl: string;
  startedAt: string;
  detectedAt: string;
  endedAt?: string | null;
  failedChecks: number;
  symptoms: string[];
  lastDetail?: string | null;
}

interface StudioOutageView {
  outage: StudioOutageRecord;
  durationSeconds?: number | null;
}

interface HostServiceState {
  kind: 'unit' | 'container' | string;
  name: string;
  state: string;
  running: boolean;
  detail?: string | null;
}

interface HostServicesView {
  host: string;
  reportedAt: string;
  bootedAt?: string | null;
  checkedCount: number;
  notRunning: HostServiceState[];
}

export interface HostRecoveryView {
  outages: StudioOutageView[];
  previousRun: { verdict?: string | null; previousStartedAt?: string | null; unclean: boolean };
  hosts: HostServicesView[];
}

const SYMPTOM_LABEL: Record<string, string> = {
  'no-connection': 'No connection',
  timeout: 'Timeout',
};

/** "http-503" reads as "HTTP 503"; an unknown symptom is shown as sent. */
export function symptomLabel(symptom: string): string {
  if (symptom.startsWith('http-')) return `HTTP ${symptom.slice(5)}`;
  return SYMPTOM_LABEL[symptom] ?? symptom;
}

export function symptomsText(symptoms: readonly string[]): string {
  return symptoms.map(symptomLabel).join(', ');
}

export function formatDuration(seconds: number | null | undefined): string {
  if (seconds == null) return 'Open';
  const minutes = Math.round(seconds / 60);
  if (minutes < 60) return `${minutes} min`;
  return `${Math.floor(minutes / 60)} h ${minutes % 60} min`;
}

export function formatUtcMinute(value: string | null | undefined): string {
  if (!value) return '';
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return value;
  return `${date.toISOString().slice(0, 16).replace('T', ' ')} UTC`;
}
