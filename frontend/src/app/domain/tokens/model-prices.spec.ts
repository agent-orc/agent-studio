import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { ModelPriceStore, modelPriceLabel } from './model-prices';
import type { TokenPriceBasis } from './token-price-basis';

const url = '/api/token-pricing/calculate';

function basis(inputPerMillion: number, outputPerMillion: number): TokenPriceBasis {
  return {
    inputPerMillion, outputPerMillion, cacheReadPerMillion: 0, cacheWritePerMillion: 0,
    currency: 'USD', validFrom: '2026-01-01', source: null, note: null, unconfirmed: false,
  };
}

const flushMicrotasks = () => new Promise<void>((resolve) => queueMicrotask(resolve));

describe('ModelPriceStore', () => {
  let store: ModelPriceStore;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    store = TestBed.inject(ModelPriceStore);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('prices every id queued in the same task with one zero-token request and caches the result', async () => {
    expect(store.priceFor('model-a')).toBeNull();
    store.ensure(['model-b', ' model-a ', '']);
    await flushMicrotasks();

    const request = http.expectOne({ url, method: 'POST' });
    expect(request.request.body.items).toEqual([
      { model: 'model-a', inputTokens: 0, outputTokens: 0, cacheReadTokens: 0, cacheWriteTokens: 0 },
      { model: 'model-b', inputTokens: 0, outputTokens: 0, cacheReadTokens: 0, cacheWriteTokens: 0 },
    ]);
    request.flush({ items: [
      { model: 'model-a', estimate: { modelKnown: true, priceBasis: basis(3, 15) } },
      { model: 'model-b', estimate: { modelKnown: false, priceBasis: basis(1, 1) } },
    ] });

    expect(store.priceFor('model-a')).toEqual(basis(3, 15));
    expect(store.priceFor('model-b')).toBeNull();
    store.ensure(['model-a', 'model-b']);
    await flushMicrotasks();
    http.expectNone(url);
  });

  it('allows a later lookup to retry after a failed request', async () => {
    store.ensure(['model-a']);
    await flushMicrotasks();
    http.expectOne(url).flush('down', { status: 503, statusText: 'Service Unavailable' });
    expect(store.priceFor('model-a')).toBeNull();

    await flushMicrotasks();
    http.expectOne(url).flush({ items: [{ model: 'model-a', estimate: { modelKnown: true, priceBasis: basis(3, 15) } }] });
    expect(store.priceFor('model-a')).toEqual(basis(3, 15));
  });
});

describe('modelPriceLabel', () => {
  it('formats input and output rates per million tokens and hides unknown prices', () => {
    expect(modelPriceLabel(basis(3, 15))).toBe('$3 / $15');
    expect(modelPriceLabel(basis(0.255, 1.5))).toBe('$0.26 / $1.5');
    expect(modelPriceLabel(null)).toBeNull();
  });
});
