import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { VoiceLookups, type LookupQuestion } from './voice-lookups';

const BASE = '/api/runner/project:Fixture%20Project/orchestrator-chat/lookups';
const QUESTION: LookupQuestion = {
  question: 'Is it ready?', recipient: { instanceId: 'TMI-1' }, place: { pageRef: '#/x', pageTitle: 'T', pageExcerpt: 'E' }, recent: [],
};
const RESULT = { spoken: 'Yes.', text: 'Yes, it is.', sources: ['FIX-1'], mark: 'proven' };

describe('VoiceLookups', () => {
  let http: HttpTestingController;
  let lookups: VoiceLookups;
  const poll = () => vi.advanceTimersByTimeAsync(1000);
  const run = () => lookups.run('Fixture Project', QUESTION, 'claude-sonnet-5-5');
  const events = (after: number) => http.expectOne(request => request.url === `${BASE}/L1/events` && request.params.get('after') === String(after));
  const start = () => http.expectOne(BASE);

  beforeEach(() => {
    vi.useFakeTimers();
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting(), VoiceLookups] });
    http = TestBed.inject(HttpTestingController);
    lookups = TestBed.inject(VoiceLookups);
  });
  afterEach(() => vi.useRealTimers());

  it('follows the steps from the last event on and returns the checked result', async () => {
    const outcome = run();
    expect(lookups.running()).toBe(true);
    const request = start();
    expect(request.request.body).toEqual(QUESTION);
    request.flush({ turnId: 'L1' });
    await vi.advanceTimersByTimeAsync(0);
    events(0).flush({ status: 'running', events: [{ type: 'step.started', seq: 1, stepId: 'a', label: 'Waiting' }, { type: 'step.completed', seq: 2, stepId: 'a' },
      { type: 'step.started', seq: 3, stepId: 'b', label: 'Reading FIX-1' }] });
    await vi.advanceTimersByTimeAsync(0);
    expect(lookups.all()[0].step).toBe('Reading FIX-1');
    await poll();
    events(3).flush({ status: 'completed', events: [{ type: 'turn.finished', seq: 4, lookup: RESULT }] });
    expect(await outcome).toMatchObject({ state: 'done', result: RESULT, step: null });
    expect(lookups.running()).toBe(false);
    http.verify();
  });

  it('stops a lookup, also when the server does not know it yet', async () => {
    const outcome = run();
    lookups.stop(lookups.all()[0].key);
    expect(lookups.all()[0].stopping).toBe(true);
    start().flush({ turnId: 'L1' });
    await vi.advanceTimersByTimeAsync(0);
    http.expectOne({ method: 'POST', url: `${BASE}/L1/stop` }).flush({});
    events(0).flush({ status: 'stopped', events: [{ type: 'turn.stopped', seq: 1 }] });
    expect(await outcome).toMatchObject({ state: 'stopped', result: null });
  });

  it('shows the reason of a refusal and of a failed lookup', async () => {
    const refused = run();
    start().flush({ code: 'chat-recipient-paused', error: 'Jordan is paused.' }, { status: 409, statusText: 'Conflict' });
    expect(await refused).toMatchObject({ state: 'failed', error: 'Jordan is paused.' });
    const failed = run();
    start().flush({ turnId: 'L1' });
    await vi.advanceTimersByTimeAsync(0);
    events(0).flush({ status: 'failed', events: [{ type: 'turn.failed', seq: 1, error: 'No checked result' }] });
    expect(await failed).toMatchObject({ state: 'failed', error: 'No checked result' });
  });

  it('survives a lost read and gives up after five in a row', async () => {
    const outcome = run();
    start().flush({ turnId: 'L1' });
    for (let read = 0; read < 5; read++) {
      await vi.advanceTimersByTimeAsync(read ? 1000 : 0);
      expect(lookups.running()).toBe(true);
      events(0).flush('', { status: 502, statusText: 'Bad gateway' });
    }
    expect(await outcome).toMatchObject({ state: 'failed', error: 'The lookup could not be followed.' });
  });

  it('stops on the server what the page lets go of', async () => {
    const outcome = run();
    start().flush({ turnId: 'L1' });
    await vi.advanceTimersByTimeAsync(0);
    events(0).flush({ status: 'running', events: [] });
    lookups.clear();
    http.expectOne({ method: 'POST', url: `${BASE}/L1/stop` }).flush({});
    await poll();
    expect(await outcome).toBeNull();
    expect(lookups.all()).toEqual([]);
    // One that was still starting is stopped as soon as it has an address.
    const starting = run();
    lookups.clear();
    start().flush({ turnId: 'L2' });
    await vi.advanceTimersByTimeAsync(0);
    http.expectOne({ method: 'POST', url: `${BASE}/L2/stop` }).flush({});
    expect(await starting).toBeNull();
    http.verify();
  });
});
