import { kvValueOf, withKvSegment, withRouteSegment } from '../../core/navigation/url-hash.util';

const key = 'mc';
const route = '/workspace/settings/tokens/model-calls';

export function modelCallScopeFromHash(hash: string): URLSearchParams {
  try {
    return new URLSearchParams(decodeURIComponent(kvValueOf(hash, key) ?? ''));
  } catch {
    return new URLSearchParams();
  }
}

export function modelCallScopeHash(hash: string, scope: URLSearchParams): string {
  return withKvSegment(withRouteSegment(hash, route), key, encodeURIComponent(scope.toString()));
}

export function modelCallLink(project: string, card?: string): string {
  return modelCallScopeHash('', new URLSearchParams(card ? { project, card, view: 'lifecycle' } : { project }));
}
