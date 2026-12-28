import { Injectable, inject } from '@angular/core';
import { SwPush } from '@angular/service-worker';

/** The service worker registers up to 30 seconds after the first start of the app. */
const WORKER_WAIT_MS = 35_000;

/** Resolves when a service worker controls the page; `SwPush` waits for one without a limit. */
function workerReady(): Promise<void> {
  const container = navigator.serviceWorker;
  return new Promise((resolve, reject) => {
    const settle = (finish: () => void) => {
      clearTimeout(limit);
      container.removeEventListener('controllerchange', ready);
      finish();
    };
    const ready = () => settle(resolve);
    const limit = setTimeout(() => settle(() => reject(new Error('No service worker controls the page.'))), WORKER_WAIT_MS);
    container.addEventListener('controllerchange', ready);
  });
}

/**
 * The push subscription of this browser (AGT-5447). It reads and ends it
 * without `SwPush`, whose streams stay silent while no worker controls the page.
 */
@Injectable({ providedIn: 'root' })
export class PushSubscriptionService {
  private readonly push = inject(SwPush, { optional: true });
  /** This browser can receive push messages at all. */
  readonly supported = !!this.push?.isEnabled && 'PushManager' in window && 'Notification' in window;

  async current(): Promise<PushSubscription | null> {
    if (!this.supported) return null;
    const registration = await navigator.serviceWorker.getRegistration();
    return await registration?.pushManager.getSubscription() ?? null;
  }

  /** Asks the person when needed. Call it directly in the tap: the iPhone asks only then. */
  async subscribe(serverPublicKey: string): Promise<PushSubscription> {
    if (!this.supported) throw new Error('This browser cannot receive messages.');
    if (!navigator.serviceWorker.controller) await workerReady();
    return this.push!.requestSubscription({ serverPublicKey });
  }

  async end(): Promise<void> {
    const subscription = await this.current();
    if (subscription && !await subscription.unsubscribe()) throw new Error('The browser kept the subscription.');
  }
}
