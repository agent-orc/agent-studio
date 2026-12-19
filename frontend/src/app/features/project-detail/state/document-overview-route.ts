import { routeSegmentOf } from '../../../core/navigation/url-hash.util';

export function overviewRouteQuery(hash = globalThis.location?.hash ?? ''): URLSearchParams | null {
  const [path, query] = (routeSegmentOf(hash) ?? '').split('?', 2);
  return path.endsWith('/workbenches') ? new URLSearchParams(query) : null;
}
