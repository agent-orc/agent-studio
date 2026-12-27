/** How old the data of the open page is. */
export interface MobilePageState {
  /** When the server gave the shown data; null while the page has none. */
  readonly at: number | null;
  /** The data comes from this device and the server has not answered yet. */
  readonly fromCopy: boolean;
  /** The last refresh failed. */
  readonly failed: boolean;
}

/** "14:20" for today, "26 December, 14:20" for an earlier day. */
function stateTime(at: number, now: Date): string {
  const date = new Date(at);
  const time = new Intl.DateTimeFormat('en-GB', { hour: '2-digit', minute: '2-digit', hour12: false }).format(date);
  if (date.toDateString() === now.toDateString()) return time;
  return `${new Intl.DateTimeFormat('en-GB', { day: 'numeric', month: 'long' }).format(date)}, ${time}`;
}

/** The line at the top of a phone page; null while the page shows the current state. */
export function stateLine(offline: boolean, page: MobilePageState | null, now: Date): string | null {
  const state = page?.at ? `State from ${stateTime(page.at, now)}.` : null;
  if (offline) return state ? `Offline. ${state}` : 'Offline.';
  if (!state) return null;
  return page!.failed ? `Could not refresh. ${state}` : page!.fromCopy ? `${state} Updating.` : null;
}

/** Stands at every button that sends something while it is disabled. */
export const OFFLINE_REASON = 'You are offline. You can send this when the connection is back.';
