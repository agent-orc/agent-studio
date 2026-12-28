import { Injectable } from '@angular/core';
import type { AuthStatus } from '../../../services/auth.service';
import { readCsrfCookie } from '../../../services/csrf-cookie';

const DATABASE = 'atp.studio.mobile.copy';
const STORE = 'entries';
const OWNER = 'owner';
/** Of each kind of {@link OpenedKind}. */
const MAX_OPENED = 10;
/** The longest session the server gives by default; an older copy opens only after the server confirmed the person. */
const MAX_OWNER_AGE_MS = 7 * 86_400_000;

/** The lists the phone keeps, one entry each, the last visit of Today, and the answers that were not sent. */
export type DeviceCopyKey = 'attention' | 'workbenches' | 'now' | 'team' | 'projects' | 'servers' | 'project-goals' | 'today' | 'listen' | 'unsent';

/** Pages about one thing; the phone keeps those opened last. */
export type OpenedKind = 'document' | 'card';

/** A stored answer of the server with the time it arrived. */
export interface DeviceCopy<T> {
  readonly at: number;
  readonly value: T;
}

interface Owner {
  readonly person: string;
  /** Digest of the session's readable CSRF cookie; null when the session has none. */
  readonly session: string | null;
  readonly status: AuthStatus;
  readonly confirmedAt: number;
}

interface StoredOpened extends DeviceCopy<unknown> {
  readonly openedAt: number;
}

function done<T>(request: IDBRequest<T>): Promise<T> {
  return new Promise((resolve, reject) => {
    request.onsuccess = () => resolve(request.result);
    request.onerror = () => reject(request.error);
  });
}

/** Digest of the CSRF cookie: it recognizes the session without storing its proof. Undefined when it cannot be made. */
async function sessionDigest(): Promise<string | null | undefined> {
  const proof = readCsrfCookie();
  if (!proof) return null;
  if (!globalThis.crypto?.subtle) return undefined;
  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(proof));
  return Array.from(new Uint8Array(digest), byte => byte.toString(16).padStart(2, '0')).join('');
}

/**
 * The copy of the phone pages on this device (AGT-5399), in IndexedDB. It
 * belongs to one person: every read and write checks the stored owner in its
 * own transaction, so an answer that arrives after a sign-out, also one in
 * another tab, is not stored. Without IndexedDB the phone works without a copy.
 */
@Injectable({ providedIn: 'root' })
export class DeviceCopyStore {
  private person: string | null = null;
  /** Counts the owner changes, so a claim that a sign-out overtook has no effect. */
  private turn = 0;
  /** Claims and deletions run one after the other. */
  private settled: Promise<unknown> = Promise.resolve();
  private database: Promise<IDBDatabase> | null = null;

  /** The session this device remembers, when the browser still holds the same one. */
  async restore(): Promise<AuthStatus | null> {
    const turn = this.turn;
    try {
      const owner = await this.run('readonly', store => done<Owner | undefined>(store.get(OWNER)));
      if (!owner || turn !== this.turn || Date.now() - owner.confirmedAt > MAX_OWNER_AGE_MS) return null;
      const session = await sessionDigest();
      // The standalone Task Server's CSRF cookie ends with the browser; a different one is still a different session.
      if (session !== owner.session && !(session === null && owner.status.standaloneTaskServer)) return null;
      if (turn !== this.turn) return null;
      this.person = owner.person;
      return owner.status;
    } catch {
      return null;
    }
  }

  /** The server confirmed this person; a copy of anybody else is deleted. */
  claim(person: string, status: AuthStatus): Promise<void> {
    const turn = ++this.turn;
    if (this.person !== person) this.person = null;
    return this.queue(async () => {
      const session = await sessionDigest();
      if (session === undefined) return;
      await this.run('readwrite', async store => {
        if (turn !== this.turn) return;
        const owner = await done<Owner | undefined>(store.get(OWNER));
        if (owner && owner.person !== person) store.clear();
        store.put({ person, session, status, confirmedAt: Date.now() } satisfies Owner, OWNER);
      });
      if (turn === this.turn) this.person = person;
    });
  }

  /** Deletes everything. */
  clear(): Promise<void> {
    ++this.turn;
    this.person = null;
    return this.queue(() => this.run('readwrite', async store => { store.clear(); }));
  }

  read<T>(key: DeviceCopyKey): Promise<DeviceCopy<T> | null> {
    return this.owned('readonly', async store => await done<DeviceCopy<T> | undefined>(store.get(key)) ?? null);
  }

  async write(key: DeviceCopyKey, value: unknown, at = Date.now()): Promise<void> {
    await this.owned('readwrite', async store => { store.put({ at, value } satisfies DeviceCopy<unknown>, key); });
  }

  async remove(key: DeviceCopyKey): Promise<void> {
    await this.owned('readwrite', async store => { store.delete(key); });
  }

  /** Reading a page counts as opening it. */
  readOpened<T>(kind: OpenedKind, key: string): Promise<DeviceCopy<T> | null> {
    return this.owned('readwrite', async store => {
      const stored = await done<StoredOpened | undefined>(store.get(`${kind}:${key}`));
      if (!stored) return null;
      store.put({ ...stored, openedAt: Date.now() }, `${kind}:${key}`);
      return stored as DeviceCopy<T>;
    });
  }

  /** Keeps the ten pages of this kind that were opened last. */
  async writeOpened(kind: OpenedKind, key: string, value: unknown): Promise<void> {
    await this.owned('readwrite', async store => {
      const now = Date.now();
      store.put({ at: now, openedAt: now, value } satisfies StoredOpened, `${kind}:${key}`);
      const range = IDBKeyRange.bound(`${kind}:`, `${kind}:\uffff`);
      const [keys, pages] = await Promise.all([done(store.getAllKeys(range)), done<StoredOpened[]>(store.getAll(range))]);
      keys.map((stored, index) => ({ stored, openedAt: pages[index].openedAt }))
        .sort((a, b) => b.openedAt - a.openedAt).slice(MAX_OPENED)
        .forEach(({ stored }) => store.delete(stored));
    });
  }

  async removeOpened(kind: OpenedKind, key: string): Promise<void> {
    await this.owned('readwrite', async store => { store.delete(`${kind}:${key}`); });
  }

  /** Runs only while the stored owner is the person of this page. Null when it is not, or when the storage fails. */
  private async owned<T>(mode: IDBTransactionMode, work: (store: IDBObjectStore) => Promise<T>): Promise<T | null> {
    await this.settled;
    const person = this.person;
    if (person === null) return null;
    try {
      return await this.run(mode, async store => {
        const owner = await done<Owner | undefined>(store.get(OWNER));
        return owner?.person === person && this.person === person ? work(store) : null;
      });
    } catch {
      // Storage full or blocked: the page works on without its copy.
      return null;
    }
  }

  private queue(work: () => Promise<void>): Promise<void> {
    const next = this.settled.then(work).catch(() => { /* No storage, so there is nothing to keep or delete. */ });
    this.settled = next;
    return next;
  }

  /** One transaction; resolves when it is committed. */
  private async run<T>(mode: IDBTransactionMode, work: (store: IDBObjectStore) => Promise<T>): Promise<T> {
    const transaction = (await this.open()).transaction(STORE, mode);
    const committed = new Promise<void>((resolve, reject) => {
      transaction.oncomplete = () => resolve();
      transaction.onerror = transaction.onabort = () => reject(transaction.error);
    });
    const [result] = await Promise.all([work(transaction.objectStore(STORE)), committed]);
    return result;
  }

  private open(): Promise<IDBDatabase> {
    return this.database ??= new Promise<IDBDatabase>((resolve, reject) => {
      const request = indexedDB.open(DATABASE, 1);
      request.onupgradeneeded = () => { request.result.createObjectStore(STORE); };
      request.onerror = () => reject(request.error);
      request.onsuccess = () => {
        const forget = () => { this.database = null; };
        // The browser may close the database of a page in the background; the next call opens it again.
        request.result.onclose = forget;
        request.result.onversionchange = () => { request.result.close(); forget(); };
        resolve(request.result);
      };
    }).catch((error: unknown) => {
      this.database = null;
      throw error;
    });
  }
}
