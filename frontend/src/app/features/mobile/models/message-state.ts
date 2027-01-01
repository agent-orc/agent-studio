/** What the "Messages" sheet shows. */
export type MessageState = 'unavailable' | 'needs-install' | 'blocked' | 'off' | 'on';

/** What the server says about push messages for this session. */
interface MessageServer {
  /** The installation, the account or the way of signing in has no push messages. */
  readonly refused: boolean;
  /** The server has a phone for this session. */
  readonly registered: boolean;
  /** The endpoint this device last sent for it; the server never returns one. */
  readonly endpoint: string | null;
}

export interface MessageFacts {
  /** The browser has a service worker and push messages. */
  readonly serviceWorker: boolean;
  readonly secure: boolean;
  readonly iphone: boolean;
  readonly homeScreen: boolean;
  readonly permission: NotificationPermission;
  /** The endpoint of the browser's subscription, or null without one. */
  readonly subscription: string | null;
  readonly server: MessageServer;
}

export function messageState(facts: MessageFacts): MessageState {
  if (!facts.secure || facts.server.refused) return 'unavailable';
  // Safari has push messages only in an app from the home screen, so this comes before the next line.
  if (facts.iphone && !facts.homeScreen) return 'needs-install';
  if (!facts.serviceWorker) return 'unavailable';
  if (facts.permission === 'denied') return 'blocked';
  return registrationMatches(facts) ? 'on' : 'off';
}

function registrationMatches({ subscription, server }: MessageFacts): boolean {
  return subscription !== null && server.registered && server.endpoint === subscription;
}

/**
 * What brings the browser and the server together again at the start of the app.
 * - `register`: the server lost this phone, or the browser renewed its endpoint.
 * - `remove`: the browser has no subscription, so nothing can arrive.
 * - `end`: the subscription was not switched on by this person. Another person
 *   used this browser before, and messages stay off until somebody switches them on.
 */
export type MessageRepair = 'register' | 'remove' | 'end';

export function messageRepair(facts: MessageFacts, switchedOnHere: boolean): MessageRepair | null {
  if (facts.subscription === null) return facts.server.registered ? 'remove' : null;
  if (registrationMatches(facts)) return null;
  return facts.server.registered || switchedOnHere ? 'register' : 'end';
}
