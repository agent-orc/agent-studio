import { DOCUMENT } from '@angular/common';
import { Injectable, computed, inject, signal } from '@angular/core';
import { original, projectIncidents, recovery, redelivery } from './incidents';
import { areas, ownsReviewHash, readRoute, routeHref, sections, type ReviewRoute } from './navigation';
import {
  allocation, backupScope, builds, captureDate, captureEnd, fieldJourneys, fieldReplicas, journeys, memoReplicas,
  projects, records, releaseMinute, releaseTime, sampleMinutes, totalCpu, windows,
} from './scenario';

const incidentTitles: Readonly<Record<string, string>> = {
  'search-latency': 'Search latency incident',
  'database-lag': 'Database replication lag',
  'follow-up': 'Search follow-up',
};

const defaultViews = { operations: 'traffic', development: 'source', delivery: 'environment', administration: 'installation' };

@Injectable()
export class HostedOperationsReview {
  private readonly document = inject(DOCUMENT);
  private readonly browser = this.document.defaultView;
  readonly route = signal(readRoute(this.browser?.location.hash ?? ''));
  readonly light = signal(!this.browser?.matchMedia('(prefers-color-scheme: dark)').matches);
  readonly query = signal('');
  readonly receipts = signal(original);
  readonly areas = areas;
  readonly sections = sections;
  readonly projects = projects;
  readonly windows = windows;
  readonly backupScope = backupScope;
  readonly captureDate = captureDate;
  readonly captureEnd = captureEnd;
  readonly releaseTime = releaseTime;
  readonly releaseMinute = releaseMinute;
  readonly project = computed(() => projects.find(project => project.id === this.route().project) ?? projects[0]);
  readonly window = computed(() => windows.find(window => window.id === this.route().range) ?? windows[0]);
  readonly memo = computed(() => this.route().project === 'memowikis' && this.route().environment === 'production');
  readonly field = computed(() => this.route().project === 'field-notes' && this.route().environment === 'production');
  readonly traffic = computed(() => {
    const range = this.route().range;
    if (this.memo()) return journeys[range];
    return this.field() ? fieldJourneys[range] : [];
  });
  readonly replicas = computed(() => this.memo() ? memoReplicas : this.field() ? fieldReplicas : []);
  readonly hosts = computed(() => this.rollup('host'));
  readonly services = computed(() => this.rollup('service'));
  readonly hotReplica = computed(() => this.replicas().find(replica => replica.id === 'search-02'));
  readonly cpu = computed(() => totalCpu(this.replicas()));
  readonly available = computed(() => allocation(this.replicas()));
  readonly projectRecords = computed(() => records[this.route().project]);
  readonly build = computed(() => builds[this.route().record] ?? builds[this.projectRecords().builds[0]]);
  readonly release = computed(() => this.projectRecords().releases.find(release => release.version === this.route().record));
  readonly deployment = computed(() => this.projectRecords().attempts.find(attempt => attempt.id === this.route().record));
  readonly attempts = computed(() => this.projectRecords().attempts.filter(attempt => attempt.environment === this.route().environment));
  readonly latest = computed(() => this.attempts()[0]);
  readonly lastSuccess = computed(() => this.attempts().find(attempt => attempt.result.startsWith('Succeeded')));
  readonly projection = computed(() => projectIncidents(this.memo() ? this.receipts() : [], this.route().project, this.route().environment));
  readonly searchIncident = computed(() => this.projection().incidents.find(incident => incident.id === 'search-latency'));
  readonly incidentTitle = computed(() => incidentTitles[this.route().record] ?? 'Incidents');
  readonly incident = computed(() => this.projection().incidents.find(incident => incident.id === this.route().record));
  readonly evidence = computed(() => {
    const filter = this.query().trim().toLowerCase();
    return this.projection().evidence.filter(row => (!this.incident() || row.event.service === this.incident()?.service)
      && Object.values(row.event).concat(row.id, row.received).join(' ').toLowerCase().includes(filter));
  });
  readonly hasDuplicate = computed(() => this.receipts().some(receipt => receipt.id === redelivery.id));
  readonly hasRecovery = computed(() => this.receipts().some(receipt => receipt.id === recovery.id));
  readonly maxLag = computed(() => Math.max(0, ...this.projection().evidence
    .filter(row => !row.duplicate).map(row => row.lag)));
  readonly chartTicks = computed(() => this.route().range === '1h'
    ? [['13:00', 780], ['13:30', 810], ['14:00', 840]] as const
    : [['08:00', 480], ['10:00', 600], ['12:00', 720], ['14:00', 840]] as const);

  syncRoute(embedded: boolean): void {
    if (!this.browser || (embedded && !ownsReviewHash(this.browser.location.hash))) return;
    const next = readRoute(this.browser.location.hash);
    const canonical = routeHref(next);
    if (this.browser.location.hash !== canonical) this.browser.history.replaceState(null, '', canonical);
    this.route.set(next);
    this.query.set('');
  }

  href(view: string, record = '', area: ReviewRoute['area'] = 'operations'): string {
    return routeHref({ ...this.route(), area, view, record });
  }

  areaHref(area: ReviewRoute['area']): string {
    return this.href(defaultViews[area], '', area);
  }

  changeScope(key: 'project' | 'environment' | 'range', value: string): void {
    if (!this.browser) return;
    const route = readRoute(this.browser.location.hash);
    const [path, query] = routeHref({ ...route, record: key === 'range' ? route.record : '' }).split('?');
    const params = new URLSearchParams(query);
    params.set(key, value);
    if (key === 'project') params.delete('environment');
    this.browser.location.hash = routeHref(readRoute(`${path}?${params}`));
  }

  title(value: string): string {
    return value.charAt(0).toUpperCase() + value.slice(1);
  }

  replay(kind: 'redelivery' | 'recovery'): void {
    const next = kind === 'redelivery' ? redelivery : recovery;
    this.receipts.update(receipts => receipts.some(receipt => receipt.id === next.id) ? receipts : [...receipts, next]);
  }

  x(minute: number): number {
    const samples = sampleMinutes[this.route().range];
    const start = samples[0];
    return (minute - start) / (840 - start) * 100;
  }

  line(trend: readonly number[], journey: string): string {
    const samples = sampleMinutes[this.route().range];
    return trend.map((value, index) => {
      const afterRecovery = journey === 'Searches' && this.hasRecovery() && index === samples.length - 1;
      return `${this.x(samples[index])},${100 - (afterRecovery ? 226 : value) / 2400 * 100}`;
    }).join(' ');
  }

  private rollup(key: 'host' | 'service') {
    const replicas = this.replicas();
    return [...new Set(replicas.map(row => row[key]))].map(id => {
      const rows = replicas.filter(row => row[key] === id);
      return {
        id, rows, used: totalCpu(rows), available: allocation(rows),
        traffic: rows.reduce((total, row) => total + row.traffic, 0),
      };
    });
  }
}
