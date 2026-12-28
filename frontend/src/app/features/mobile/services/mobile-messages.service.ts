import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { DestroyRef, Injectable, computed, effect, inject, signal, untracked } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { AuthSessionState, MOBILE_MESSAGES_STORAGE_KEY } from '../../../services/auth.service';
import { PushSubscriptionService } from '../../../services/push-subscription.service';
import { connectionLost } from '../../../services/server-connection.service';
import {
  DEFAULT_MESSAGE_SETTINGS, madeForKey, readKeptRegistration, readMessageAnswer, type KeptRegistration, type MessageDevice,
  type MessageSettings,
} from '../models/message-device';
import { messageRepair, messageState, type MessageFacts } from '../models/message-state';
import { MobileConnectionService } from './mobile-connection.service';
import { MobileInstallService } from './mobile-install.service';
import { personOf } from './person';

const PUSH = '/api/operator/push';
const CURRENT = `${PUSH}/devices/current`;
const NAMES = { iphone: 'iPhone', android: 'Android phone' } as const;
const FAILED = 'That did not work.';
const TOO_MANY_TESTS = 'You can send three test messages per minute. Please wait a moment.';

function permissionNow(): NotificationPermission {
  return 'Notification' in window ? Notification.permission : 'default';
}

function status(error: unknown): number | null {
  return error instanceof HttpErrorResponse ? error.status : null;
}

/**
 * Push messages on this phone (AGT-5447). At the start of the phone view it
 * brings the browser's subscription and the server's registration together;
 * after that it only follows what the person does in the "Messages" sheet.
 */
@Injectable({ providedIn: 'root' })
export class MobileMessagesService {
  private readonly http = inject(HttpClient);
  private readonly push = inject(PushSubscriptionService);
  private readonly session = inject(AuthSessionState);
  private readonly install = inject(MobileInstallService);
  private readonly connection = inject(MobileConnectionService);

  private readonly permission = signal(permissionNow());
  private readonly subscription = signal<PushSubscription | null>(null);
  private readonly refused = signal(false);
  private readonly registration = signal<MessageDevice | null>(null);
  private readonly sentEndpoint = signal<string | null>(null);
  /** The server answered; without that "off" is only a guess. */
  private readonly known = signal(false);
  private publicKey: string | null = null;
  /** The registration as the server confirmed it; a refused change returns to it. */
  private confirmed: MessageDevice | null = null;
  private changes = 0;
  /** Reads and writes run one after the other, so an old answer never replaces a new one. */
  private line: Promise<unknown> = Promise.resolve();
  private reading: Promise<void> | null = null;

  /** The phone of this session with its settings, or null while messages are off. */
  readonly device = this.registration.asReadonly();
  private readonly facts = computed<MessageFacts>(() => ({
    serviceWorker: this.push.supported,
    secure: window.isSecureContext,
    iphone: this.install.platform === 'iphone',
    homeScreen: this.install.installed(),
    permission: this.permission(),
    subscription: this.subscription()?.endpoint ?? null,
    server: { refused: this.refused(), registered: this.registration() !== null, endpoint: this.sentEndpoint() },
  }));
  /** Null while only the server can tell whether messages are on. */
  readonly state = computed(() => {
    const state = messageState(this.facts());
    return state === 'off' && !this.known() ? null : state;
  });
  /** Why the server did not answer. */
  readonly unread = signal<'error' | 'offline' | null>(null);
  /** A step that has to end before the next one. */
  readonly busy = signal(false);
  readonly failure = signal<{ readonly message: string; readonly retry: () => void } | null>(null);
  readonly tested = signal(false);

  constructor() {
    const started = effect(() => {
      if (!this.session.confirmed()) return;
      started.destroy();
      untracked(() => void this.load());
    });
    this.connection.onReturn(() => { if (!this.known()) void this.load(); });
    // The person may come back from the settings of the phone.
    const onVisible = () => {
      if (document.visibilityState === 'visible' && permissionNow() !== this.permission()) void this.load();
    };
    document.addEventListener('visibilitychange', onVisible);
    inject(DestroyRef).onDestroy(() => document.removeEventListener('visibilitychange', onVisible));
  }

  /** Read the state from the browser and the server, and repair what differs. */
  load(): Promise<void> {
    return this.reading ??= this.after(() => this.read()).finally(() => { this.reading = null; });
  }

  /** The sheet opened: the results of the last visit are old. */
  reopen(): void {
    this.failure.set(null);
    this.tested.set(false);
    void this.load();
  }

  async switchOn(): Promise<void> {
    const key = this.publicKey;
    if (!key || this.busy()) return;
    await this.step(async () => {
      try {
        // Nothing may wait before this call: the iPhone asks the person only directly after a tap.
        const subscription = await this.push.subscribe(key);
        await this.after(() => this.save(subscription, DEFAULT_MESSAGE_SETTINGS));
        this.subscription.set(subscription);
      } catch (error: unknown) {
        await this.endHere().catch(() => { /* The next start of the app ends it. */ });
        throw error;
      } finally {
        this.permission.set(permissionNow());
      }
    }, () => void this.switchOn());
    if (this.permission() === 'denied') this.failure.set(null);
  }

  /** Shows the change at once and sends it. */
  async change(patch: Partial<MessageSettings>): Promise<void> {
    const device = this.registration();
    const subscription = this.subscription();
    if (!device || !subscription) return;
    const wanted = { ...device, ...patch };
    const change = ++this.changes;
    this.registration.set(wanted);
    this.failure.set(null);
    try {
      await this.after(() => this.save(subscription, wanted, () => change === this.changes));
    } catch {
      if (change !== this.changes) return;
      this.registration.set(this.confirmed);
      this.failure.set({ message: FAILED, retry: () => void this.change(patch) });
    }
  }

  async test(): Promise<void> {
    const device = this.registration();
    if (!device || this.busy()) return;
    this.tested.set(false);
    await this.step(async () => {
      try {
        await this.after(() => firstValueFrom(this.http.post(`${PUSH}/devices/${encodeURIComponent(device.id)}/test`, null)));
        this.tested.set(true);
      } catch (error: unknown) {
        // The server no longer has this phone; reading registers it again.
        if (status(error) === 404) await this.load();
        throw error;
      }
    }, () => void this.test());
  }

  async switchOff(): Promise<void> {
    const device = this.registration();
    if (this.busy()) return;
    await this.step(() => this.after(async () => {
      await this.endHere();
      this.setDevice(null);
      // Without a subscription nothing arrives any more; the next start of the app repeats a failed delete.
      if (device) await this.remove(device).catch(() => undefined);
    }), () => void this.switchOff());
  }

  /** A sign-out that failed has already ended the subscription; the person is still signed in and wants the messages. */
  async restore(): Promise<void> {
    const kept = this.kept();
    if (kept && this.publicKey && !await this.push.current()) {
      try {
        const subscription = await this.push.subscribe(this.publicKey);
        await this.after(() => this.save(subscription, kept));
      } catch { /* The next line removes the phone, and the sheet says "Off". */ }
    }
    await this.load();
  }

  private after<T>(work: () => Promise<T>): Promise<T> {
    const next = this.line.then(work);
    this.line = next.catch(() => undefined);
    return next;
  }

  private async step(work: () => Promise<void>, retry: () => void): Promise<void> {
    this.busy.set(true);
    this.failure.set(null);
    try {
      await work();
    } catch (error: unknown) {
      this.failure.set({ message: status(error) === 429 ? TOO_MANY_TESTS : FAILED, retry });
    } finally {
      this.busy.set(false);
    }
  }

  private async read(): Promise<void> {
    this.permission.set(permissionNow());
    const person = this.person();
    // Only a signed-in person has phones. A local Studio has none.
    if (!person) {
      this.refused.set(true);
      return;
    }
    const without = messageState(this.facts());
    if (without === 'needs-install' || !this.push.supported) return;
    try {
      const answer = readMessageAnswer(await firstValueFrom(this.http.get<unknown>(PUSH)));
      if (!answer) throw new Error('The answer has no public key.');
      this.publicKey = answer.publicKey;
      this.refused.set(false);
      this.setDevice(answer.devices.find(device => device.current) ?? null);
      await this.repair(answer.publicKey, person);
      this.known.set(true);
      this.unread.set(null);
    } catch (error: unknown) {
      if ([401, 403, 404].includes(status(error) ?? 0)) this.refused.set(true);
      else this.unread.set(connectionLost(error) || this.connection.offline() ? 'offline' : 'error');
    }
  }

  private async repair(publicKey: string, person: string): Promise<void> {
    const kept = this.kept();
    const mine = kept?.person === person;
    let subscription = await this.push.current();
    if (subscription && !madeForKey(subscription, publicKey)) {
      await this.push.end();
      subscription = mine ? await this.push.subscribe(publicKey).catch(() => null) : null;
    }
    this.subscription.set(subscription);
    this.sentEndpoint.set(mine ? kept.endpoint : null);
    const device = this.registration();
    switch (messageRepair(this.facts(), mine)) {
      case 'register':
        try {
          await this.save(subscription!, device ?? kept!);
        } catch (error: unknown) {
          // The server refused it: messages are off, and the person can switch them on again.
          if (connectionLost(error)) throw error;
          this.setDevice(null);
        }
        break;
      case 'remove':
        await this.remove(device!);
        this.setDevice(null);
        this.forget();
        break;
      case 'end':
        await this.endHere();
        break;
    }
  }

  /** Registers this phone or changes it. The request is always complete, so it also works when the server lost the phone. */
  private async save(subscription: PushSubscription, { mode, quietTime }: MessageSettings, latest = () => true): Promise<void> {
    const { keys } = subscription.toJSON();
    const { platform } = this.install;
    const saved = await firstValueFrom(this.http.put<MessageDevice>(CURRENT, {
      endpoint: subscription.endpoint, p256dh: keys?.['p256dh'], auth: keys?.['auth'],
      name: platform ? NAMES[platform] : 'Browser', timeZone: new Intl.DateTimeFormat('en-GB').resolvedOptions().timeZone, mode, quietTime,
    }));
    this.confirmed = saved;
    if (latest()) this.registration.set(saved);
    this.sentEndpoint.set(subscription.endpoint);
    const person = this.person();
    if (person) this.keep({ person, endpoint: subscription.endpoint, mode: saved.mode, quietTime: saved.quietTime });
  }

  private async remove(device: MessageDevice): Promise<void> {
    try {
      await firstValueFrom(this.http.delete(`${PUSH}/devices/${encodeURIComponent(device.id)}`));
    } catch (error: unknown) {
      if (status(error) !== 404) throw error;
    }
  }

  private async endHere(): Promise<void> {
    await this.push.end();
    this.subscription.set(null);
    this.forget();
  }

  private setDevice(device: MessageDevice | null): void {
    this.confirmed = device;
    this.registration.set(device);
  }

  private person(): string | null {
    return this.session.networkedAuthenticated() ? personOf(this.session.status()) : null;
  }

  private kept(): KeptRegistration | null {
    try { return readKeptRegistration(localStorage.getItem(MOBILE_MESSAGES_STORAGE_KEY)); } catch { return null; }
  }

  private keep(registration: KeptRegistration): void {
    try { localStorage.setItem(MOBILE_MESSAGES_STORAGE_KEY, JSON.stringify(registration)); } catch { /* Storage blocked: the next start registers again. */ }
  }

  private forget(): void {
    this.sentEndpoint.set(null);
    try { localStorage.removeItem(MOBILE_MESSAGES_STORAGE_KEY); } catch { /* Storage blocked: nothing was kept. */ }
  }
}
