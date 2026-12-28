/** A card of the page: it loads on its own, and `missing` is a route this server does not have. */
export type SetupPart<T> = { readonly state: 'loading' | 'failed' | 'missing' } | { readonly state: 'ready'; readonly value: T };

export function loaded<T>(part: SetupPart<T>): T | null {
  return part.state === 'ready' ? part.value : null;
}
