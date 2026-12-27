import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { AuthService, AuthSessionState, MOBILE_READING_STORAGE_KEY } from '../../../../../services/auth.service';
import { ReadingMemoryStore } from './reading-memory.store';

function open(): ReadingMemoryStore {
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
  return TestBed.inject(ReadingMemoryStore);
}

describe('ReadingMemoryStore', () => {
  beforeEach(() => localStorage.removeItem(MOBILE_READING_STORAGE_KEY));
  afterEach(() => localStorage.removeItem(MOBILE_READING_STORAGE_KEY));

  it('keeps place, text size and segment for the next visit', () => {
    const store = open();
    store.open('p/a');
    store.update('p/a', { progress: 0.4, textSize: 'large', segment: 'full', answered: ['one'] });
    expect(open().marks()['p/a']).toMatchObject({ progress: 0.4, textSize: 'large', segment: 'full', answered: ['one'], readVersion: null });
  });

  it('starts a new document in the last text size and a read one at its beginning', () => {
    const store = open();
    store.open('p/a');
    store.update('p/a', { progress: 1, textSize: 'large', readVersion: 'v1' });
    expect(store.open('p/b')).toMatchObject({ progress: 0, textSize: 'large', segment: 'short' });
    expect(store.open('p/a')).toMatchObject({ progress: 0, readVersion: 'v1' });
  });

  it('drops the oldest documents beyond 300 and ignores damaged entries', () => {
    const mark = (index: number) => ({ openedAt: `2026-01-01T00:00:00.${String(index).padStart(3, '0')}Z`, segment: 'short', textSize: 'small',
      progress: 0, readVersion: null, answered: [] });
    localStorage.setItem(MOBILE_READING_STORAGE_KEY, JSON.stringify({
      ...Object.fromEntries(Array.from({ length: 300 }, (_, index) => [`p/${index}`, mark(index)])), 'p/broken': { progress: 'x' },
    }));
    const store = open();
    expect(store.marks()['p/broken']).toBeUndefined();
    store.open('p/new');
    expect(Object.keys(store.marks())).toHaveLength(300);
    expect(store.marks()['p/0']).toBeUndefined();
    localStorage.setItem(MOBILE_READING_STORAGE_KEY, '{not json');
    expect(open().marks()).toEqual({});
  });

  it('forgets everything on sign-out, but not when a session expires', () => {
    const store = open();
    store.open('p/a');
    TestBed.inject(AuthSessionState).expireNetworkedSession();
    expect(store.marks()['p/a']).toBeDefined();
    expect(localStorage.getItem(MOBILE_READING_STORAGE_KEY)).not.toBeNull();

    TestBed.inject(AuthService).logout().subscribe();
    TestBed.inject(HttpTestingController).expectOne(request => request.url.endsWith('/logout')).flush(null);
    expect(store.marks()).toEqual({});
    expect(localStorage.getItem(MOBILE_READING_STORAGE_KEY)).toBeNull();
  });
});
