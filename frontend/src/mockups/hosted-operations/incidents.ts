interface Event {
  readonly id: string;
  readonly service: string;
  readonly replica: string;
  readonly signal: 'latency' | 'saturation' | 'replication';
  readonly state: 'firing' | 'resolved';
  readonly time: string;
  readonly message: string;
}

const firstSearch: Event = {
  id: 'am-6101', service: 'Search', replica: 'search-02', signal: 'latency', state: 'firing', time: '13:23:15',
  message: 'Search timeouts exceeded 5%. Trace tr-274-19 spent 1,740 ms waiting in the query queue.',
};

export interface Receipt {
  readonly id: string;
  readonly received: string;
  readonly event: Event;
}

export const original: readonly Receipt[] = [
  { id: 'rx-01', received: '13:23:17', event: firstSearch },
  { id: 'rx-02', received: '13:24:09', event: { ...firstSearch, id: 'am-6102', time: '13:24:07', message: 'Search latency still above 1 s on search-02.' } },
  { id: 'rx-03', received: '13:24:12', event: { ...firstSearch, id: 'am-6103', time: '13:24:10', signal: 'saturation', message: 'Search replica CPU at 97% of allocation.' } },
  { id: 'rx-04', received: '13:26:37', event: { id: 'am-6130', service: 'Database', replica: 'postgres-01', signal: 'replication', state: 'firing', time: '13:26:34', message: 'Replication lag exceeded 20 s. The primary continues serving reads.' } },
  { id: 'rx-05', received: '13:29:04', event: { ...firstSearch, id: 'am-6110', replica: 'search-01', time: '13:29:02', message: 'Search-01 recorded upstream timeouts.' } },
];

export const redelivery: Receipt = { id: 'rx-06', received: '13:54:10', event: firstSearch };
export const recovery: Receipt = {
  id: 'rx-07', received: '13:59:54',
  event: { ...firstSearch, id: 'am-6220', state: 'resolved', time: '13:57:10', message: 'Both search replicas cleared the latency threshold. Synthetic search returned results.' },
};

const incidentIds = { Search: 'search-latency', Database: 'database-lag' } as const;

function seconds(time: string): number {
  const [hour, minute, second] = time.split(':').map(Number);
  return hour * 3600 + minute * 60 + second;
}

export function projectIncidents(receipts: readonly Receipt[], project: string, environment: string) {
  const sources = new Set<string>();
  const evidence = [...receipts].sort((a, b) => a.received.localeCompare(b.received)).map(receipt => {
    const key = receipt.event.id;
    const duplicate = sources.has(key);
    sources.add(key);
    return { ...receipt, duplicate, lag: seconds(receipt.received) - seconds(receipt.event.time) };
  });
  const unique = evidence.filter(row => !row.duplicate).map(row => row.event).sort((a, b) => a.time.localeCompare(b.time));
  const inhibited = new Set<string>();
  const firing = new Set<string>();
  for (const event of unique) {
    const key = `${event.service}/${event.replica}`;
    if (event.signal === 'latency') {
      if (event.state === 'firing') firing.add(key);
      else firing.delete(key);
    } else if (event.signal === 'saturation' && firing.has(key)) {
      inhibited.add(event.id);
    }
  }
  const incidents = Object.entries(incidentIds).map(([service, id]) => {
    const events = unique.filter(event => event.service === service);
    const notifications = events.filter(event => !inhibited.has(event.id));
    const first = notifications[0];
    const last = notifications.at(-1);
    return {
      id, service, group: [project, environment, service.toLowerCase()].join('/'),
      first: first?.time, last: last?.time, resolved: last?.state === 'resolved',
      replicas: [...new Set(notifications.map(event => event.replica))],
      count: events.length, inhibited: events.length - notifications.length,
    };
  }).filter(incident => incident.first);
  return { evidence: evidence.map(row => ({ ...row, inhibited: inhibited.has(row.event.id) })), incidents };
}
