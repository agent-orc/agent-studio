import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { ConsumerModelPolicy, QuotaApiService } from './quota-api.service';

describe('QuotaApiService consumer policy writes', () => {
  it('sends one-shot model edits and the inherited dial as exclusive choices', () => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    const http = TestBed.inject(HttpTestingController);
    const api = TestBed.inject(QuotaApiService);
    const primary = { cli: 'claude', model: 'chosen-model', thinking: 'high' };
    const inherited: ConsumerModelPolicy = {
      primary: null, route: 'token-economy', fallbacks: 'catalogue',
      sameClassOnly: false, stickyWithinCard: false, costGuardFactor: 3,
    };
    function save(consumer: string, setting: ConsumerModelPolicy): ConsumerModelPolicy {
      api.setConsumerPolicy(consumer, setting).subscribe();
      const request = http.expectOne('/api/model-selection/policy/consumers/' + consumer);
      expect(request.request.method).toBe('PUT');
      request.flush({});
      return request.request.body;
    }

    const pinned = save('one-shot', { ...inherited, primary });
    expect(pinned).toEqual({ ...inherited, primary, route: null });
    expect(save('one-shot', { ...pinned, primary: null })).toEqual(inherited);
    expect(save('one-shot', { ...inherited, fallbacks: [primary] }).route).toBeNull();
    const coding = { ...inherited, route: 'qualification' };
    expect(save('coding', coding)).toEqual(coding);
    http.verify();
  });
});
