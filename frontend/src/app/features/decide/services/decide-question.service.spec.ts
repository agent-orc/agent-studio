import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting, type TestRequest } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import type { DecisionDetail } from '../../operator-attention';
import { TaskService } from '../../../services/task.service';
import type { DecideItem } from '../models/decide-item';
import type { DecideKind, DecideQuestion } from '../models/decide-question';
import { DecideQuestionService } from './decide-question.service';

const base: DecideItem = {
  occurrenceId: 'escalation.opened|PROJ-1|ALPHA-1', subjectKind: 'card', subjectKey: 'ALPHA-1', group: 'stuck', title: 'Which path?',
  shortText: '', waitingSince: '2026-12-27T10:00:00Z', project: 'PROJ-1',
};

function question(kind: DecideKind, detail: Partial<DecisionDetail> = {}, item: Partial<DecideItem> = {}): DecideQuestion {
  return {
    item: { ...base, ...item }, kind, title: 'Which path?', text: '', options: [{ id: 'cold', label: 'Cold host' }],
    facts: [], checks: [], pictures: [], files: [], fileCount: 0,
    detail: { ...base, revision: 'r1', owner: { label: 'Card', href: '/api/tasks/ALPHA-1?project=PROJ-1' }, evidence: [],
      delivery: { cardRevision: 'c1' }, recommendation: { state: 'unavailable' }, permittedActions: [], ...detail } as unknown as DecisionDetail,
  };
}

describe('DecideQuestionService', () => {
  let service: DecideQuestionService;
  let http: HttpTestingController;
  const tasks = { continueJob: vi.fn(), decideCard: vi.fn() };

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
      { provide: TaskService, useValue: tasks }] });
    service = TestBed.inject(DecideQuestionService);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    vi.resetAllMocks();
    TestBed.resetTestingModule();
  });

  async function next(url: string): Promise<TestRequest> {
    return vi.waitFor(() => http.expectOne(url));
  }

  it('repeats a lost request with the same key, and uses a new key after a refusal', async () => {
    const url = '/api/operator/attention/PROJ-1/cards/ALPHA-1/accept';
    const accept = question('delivery');
    const reply = { optionIds: ['accept'], instruction: '' };
    const keys: string[] = [];
    const answers: [unknown, { status: number; statusText: string }][] = [
      [new ProgressEvent('error'), { status: 0, statusText: '' }],
      [{ error: 'refused', message: 'Another problem must be solved first.' }, { status: 409, statusText: 'Conflict' }],
      [{ id: 'x', status: 'applied', intent: {}, evidence: [] }, { status: 200, statusText: 'OK' }],
    ];
    const outcomes = [];
    for (const [body, status] of answers) {
      const sending = service.send(accept, reply);
      const request = await next(url);
      keys.push((request.request.body as { idempotencyKey: string }).idempotencyKey);
      if (status.status === 0) request.error(body as ProgressEvent);
      else request.flush(body as object, status);
      outcomes.push(await sending);
    }
    expect(keys[1]).toBe(keys[0]);
    expect(keys[2]).not.toBe(keys[1]);
    expect(outcomes.map(outcome => outcome.kind)).toEqual(['failed', 'failed', 'sent']);
    expect(outcomes[1]).toMatchObject({ message: 'Another problem must be solved first.' });
  });

  it('sends the reason of the Owner group when the server only permits an acceptance with a reason', async () => {
    const accept = question('delivery', { permittedActions: [{ id: 'accept-with-reason', owner: { label: '', href: '' }, requiresReason: true }] },
      { group: 'accept', ownerReason: { sentence: 'There is no proof.', selectable: true } });
    const sending = service.send(accept, { optionIds: ['accept'], instruction: '' });
    const request = await next('/api/operator/attention/PROJ-1/cards/ALPHA-1/accept-with-reason');
    expect(request.request.body).toMatchObject({ reason: 'Chosen in the phone view. There is no proof.' });
    request.flush({ id: 'x', status: 'applied', intent: {}, evidence: [] });
    expect(await sending).toEqual({ kind: 'sent' });
  });

  it('does not continue a stuck card whose question changed', async () => {
    const sending = service.send(question('stuck'), { optionIds: ['cold'], instruction: '' });
    const read = await next('/api/operator/attention/detail');
    expect(read.request.body).toMatchObject({ view: 'brief', revision: 'r1' });
    read.flush({ error: 'stale-revision' }, { status: 412, statusText: 'Precondition failed' });
    expect(await sending).toEqual({ kind: 'changed' });
    expect(tasks.continueJob).not.toHaveBeenCalled();
  });

  it('asks for the second factor and hides machine text of a refusal', async () => {
    const hire = question('hire', {}, { subjectKind: 'record', subjectKey: 'team-hire-approval:one' });
    const url = '/api/decision-records/team-hire-approval%3Aone/approve-team-hire';
    const reply = { optionIds: ['approve'], instruction: '' };
    let sending = service.send(hire, reply);
    (await next(url)).flush({ error: 'step-up-required', message: 'Verify again.' }, { status: 403, statusText: 'Forbidden' });
    expect(await sending).toEqual({ kind: 'step-up' });
    sending = service.send(hire, reply);
    (await next(url)).flush({ error: 'broken', message: 'run_4f2a9c81 failed at a1b2c3d4e5' }, { status: 500, statusText: 'Error' });
    expect(await sending).toEqual({ kind: 'failed', message: 'Your answer was not saved. Please try again.' });
    sending = service.send(hire, reply);
    (await next(url)).flush({ error: 'decided', message: 'Already decided.' }, { status: 409, statusText: 'Conflict' });
    expect(await sending).toEqual({ kind: 'changed' });
  });

  it('keeps the other recorded answers of a document', async () => {
    const other = { decisionId: 'host', kind: 'single' as const, selectedOptionIds: ['one'], comment: null };
    const sending = service.send(question('dossier', { subjectKey: 'plan', decisionId: 'restore', decisionKind: 'single',
      dossierFingerprint: 'f1', dossierResponses: [other] }), { optionIds: ['cold'], instruction: '', comment: ' One hour is enough. ' });
    const url = '/api/projects/PROJ-1/workbenches/plan/decisions/';
    const prepare = await next(url + 'prepare');
    const { responses } = prepare.request.body as { responses: { decisionId: string; comment: string | null }[] };
    expect(responses.map(response => [response.decisionId, response.comment])).toEqual([['host', null], ['restore', 'One hour is enough.']]);
    prepare.flush({ success: true, revision: 'v2', fingerprint: 'f2', responses: [] });
    const confirm = await next(url + 'confirm');
    expect(confirm.request.body).toMatchObject({ expectedFingerprint: 'f2', confirmed: true, outcome: 'record-only' });
    confirm.flush({ success: true, decisionStage: 'succeeded', responses });
    expect(await sending).toEqual({ kind: 'sent' });
  });

  describe('for a question of a member', () => {
    const url = '/api/workspaces/ws-1/team-members/items/pit_1';
    const asked: DecideItem = { ...base, subjectKind: 'team-member-item', subjectKey: 'pit_1', group: 'questions',
      member: { workspaceId: 'ws-1', instanceId: 'TMI-2', roleId: 'release-manager', name: 'Casey', role: 'Release manager' } };
    const request = { state: 'open', title: 'When does it go live?', body: 'It is ready.', options: ['Today', 'On Monday'] };
    const decided = { ...request, state: 'accepted', decisionOutcome: { chosenOption: 'On Monday' } };
    const reply = { optionIds: ['option-2'], instruction: '' };

    async function loaded(): Promise<DecideQuestion> {
      const loading = service.load(asked);
      (await next(url)).flush(request);
      return (await loading)!;
    }

    it('sends the text of the chosen option', async () => {
      const sending = service.send(await loaded(), reply);
      (await next(url)).flush(request);
      const sent = await next(url + '/decision');
      expect([sent.request.method, sent.request.body]).toEqual(['POST', { chosenOption: 'On Monday' }]);
      sent.flush(decided);
      expect(await sending).toEqual({ kind: 'sent' });
    });

    it('sends nothing when the member wrote the question anew, or the same answer is stored', async () => {
      const shown = await loaded();
      for (const [now, outcome] of [
        [{ ...request, options: ['Today', 'On Friday'] }, 'changed'], [{ ...request, body: 'It is not ready.' }, 'changed'],
        [{ ...decided, decisionOutcome: { chosenOption: 'Today' } }, 'changed'], [decided, 'sent'],
      ] as const) {
        const sending = service.send(shown, reply);
        (await next(url)).flush(now);
        expect(await sending).toEqual({ kind: outcome });
        http.expectNone(url + '/decision');
      }
    });

    it('reads a conflict as answered by somebody else, and does not confirm an answer the server did not store', async () => {
      const shown = await loaded();
      for (const [body, status, outcome] of [
        [{ error: 'team-member-item-already-decided', message: 'Already decided.' }, 409, 'changed'], [{ ...decided, decisionOutcome: {} }, 200, 'failed'],
      ] as const) {
        const sending = service.send(shown, reply);
        (await next(url)).flush(request);
        (await next(url + '/decision')).flush(body, { status, statusText: 'Answer' });
        expect(await sending).toMatchObject({ kind: outcome });
      }
    });
  });

  it('records no invented comment in a document', async () => {
    const sending = service.send(question('dossier', { subjectKey: 'plan', decisionId: 'restore', decisionKind: 'single',
      dossierFingerprint: 'f1', dossierResponses: [] }), { optionIds: ['cold'], instruction: '' });
    const prepare = await next('/api/projects/PROJ-1/workbenches/plan/decisions/prepare');
    expect(prepare.request.body).toMatchObject({ responses: [{ decisionId: 'restore', comment: null }] });
    prepare.flush({ success: false, error: 'stop' });
    expect((await sending).kind).toBe('failed');
  });

  it('reads an item that does not wait any more as no question', async () => {
    const loading = service.load(base);
    (await next('/api/operator/attention/detail')).flush(null, { status: 404, statusText: 'Not found' });
    expect(await loading).toBeNull();
  });
});
