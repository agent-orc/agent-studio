import { projects, records, windows } from './scenario';

export const areas = [
  { id: 'operations', label: 'Operations' },
  { id: 'development', label: 'Development' },
  { id: 'delivery', label: 'Delivery' },
  { id: 'administration', label: 'Administration' },
] as const;

export const sections = [
  { id: 'traffic', label: 'Traffic and journeys' },
  { id: 'resources', label: 'Runtime resources' },
  { id: 'incidents', label: 'Incidents' },
  { id: 'recovery', label: 'Recovery' },
] as const;

export interface ReviewRoute {
  readonly area: typeof areas[number]['id'];
  readonly view: string;
  readonly record: string;
  readonly project: typeof projects[number]['id'];
  readonly environment: string;
  readonly range: typeof windows[number]['id'];
}

export function ownsReviewHash(hash: string): boolean {
  const [path] = hash.replace(/^#\/?/, '').split('?');
  const [base, section] = path.split('/');
  switch (base) {
    case 'operations': return !section || section === 'connect' || sections.some(item => item.id === section);
    case 'development': return !section || ['source', 'build', 'artifact'].includes(section);
    case 'delivery': return !section || ['environment', 'environments', 'release', 'releases', 'deployment', 'deployments'].includes(section);
    case 'administration': return !section || section === 'installation';
    default: return base === 'insights' && section === 'usage';
  }
}

export function readRoute(hash: string): ReviewRoute {
  const [path, query] = hash.replace(/^#\/?/, '').split('?');
  const params = new URLSearchParams(query);
  const [base, section, pathRecord = ''] = path.split('/');
  const project = projects.find(item => item.id === params.get('project')) ?? projects[0];
  const environments: readonly string[] = project.environments;
  const requestedEnvironment = params.get('environment') ?? params.get('environmentId')
    ?? (base === 'delivery' && section === 'environments' ? pathRecord : '');
  const environment = environments.includes(requestedEnvironment) ? requestedEnvironment : environments[0] ?? '';
  const range = windows.find(window => window.id === params.get('range'))?.id ?? windows[0].id;

  const area = base === 'insights' && section === 'usage'
    ? 'development'
    : areas.find(item => item.id === (params.get('view') ?? base))?.id ?? 'operations';
  const record = pathRecord || params.get('record') || '';
  const projectRecords = records[project.id];
  const context = { project: project.id, environment, range };

  if (area === 'development') {
    const builds: readonly string[] = projectRecords.builds;
    if (section === 'artifact' || section === 'build') {
      return { ...context, area, view: 'build', record: builds.includes(record) ? record : builds[0] };
    }
    return { ...context, area, view: 'source', record: '' };
  }
  if (area === 'delivery') {
    if ((section === 'release' || section === 'releases') && projectRecords.releases.some(release => release.version === record)) {
      return { ...context, area, view: 'release', record };
    }
    if ((section === 'deployment' || section === 'deployments') && projectRecords.attempts.some(attempt => attempt.id === record && attempt.environment === environment)) {
      return { ...context, area, view: 'deployment', record };
    }
    return { ...context, area, view: 'environment', record: '' };
  }
  if (area === 'administration') {
    return { ...context, area, view: 'installation', record: '' };
  }
  const view = sections.find(item => item.id === section)?.id ?? (section === 'connect' ? section : 'traffic');
  const incident = project.id === 'memowikis' && environment === 'production' && view === 'incidents'
    && ['search-latency', 'database-lag', 'follow-up'].includes(record);
  const replica = project.id === 'memowikis' && environment === 'production' && view === 'resources' && record === 'search-02';
  return { ...context, area, view, record: incident || replica ? record : '' };
}

export function routeHref({ area, view, record, project, environment, range }: ReviewRoute): string {
  const params = new URLSearchParams({ project, range });
  if (environment) params.set('environment', environment);
  return `#${area}/${view}${record ? '/' + record : ''}?${params}`;
}
