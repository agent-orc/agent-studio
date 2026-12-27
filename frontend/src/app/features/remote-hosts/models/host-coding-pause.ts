import type { HostCodingPause } from '../../../models/task.model';
import type { RemoteHost } from './remote-host.model';

/** True when the pause time has run out and the host waits for, or prepares, its one card. */
export function hostCodingPauseIsOver(pause: HostCodingPause, now: number): boolean {
  return pause.state !== 'paused' || Date.parse(pause.endsAt) <= now;
}

/** AGT-5478: what the pause allows now. The page clock moves an ended pause on between two reads. */
export function hostCodingPauseLabel(pause: HostCodingPause, now: number): string {
  if (pause.state === 'tests-card') return `Testing one card: ${pause.testCard ?? 'unknown'}`;
  return hostCodingPauseIsOver(pause, now)
    ? 'Paused: gets one card next'
    : `Paused for new coding work for ${Math.ceil((Date.parse(pause.endsAt) - now) / 60_000)} min`;
}

/** Live roles whose host is paused after failed preparations, the longest-paused first. */
export function hostsPaused(hosts: readonly RemoteHost[]): RemoteHost[] {
  return hosts
    .filter(host => host.status !== 'retired' && host.codingPause)
    .sort((left, right) => Date.parse(left.codingPause!.startedAt) - Date.parse(right.codingPause!.startedAt)
      || left.name.localeCompare(right.name));
}
