import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { DecideListService, DecideQuestionService, type DecideItem, type DecideOutcome, type DecideQuestion } from '../../../decide';
import { MorningRoundService } from './morning-round.service';
import { RoundAnswersService } from './round-answers.service';

function item(key: string, title: string, more: Partial<DecideItem> = {}): DecideItem {
  return { occurrenceId: key, subjectKind: 'card', subjectKey: key, group: 'questions', title, shortText: '', waitingSince: '2026-12-28T05:00:00Z', project: 'P-1', ...more };
}

const CARD = item('card', 'One cluster?', { waitingSince: '2026-12-26T05:00:00Z' });
const PATH = item('path', 'Which path?', { subjectKind: 'dossier', subjectKey: 'plan' });
const COPY = item('copy', 'Which copy?', { subjectKind: 'dossier', subjectKey: 'plan', waitingSince: '2026-12-28T06:00:00Z' });
const RELEASE = item('approval', 'Put version 2 into production', { subjectKind: 'attention', project: undefined });
const OTHER = item('other', 'Of another project', { project: 'P-2' });

/** The list and the calls of the Decide page, held in memory. */
class FakeServer {
  readonly items = signal<readonly DecideItem[]>([CARD, PATH, COPY, RELEASE, OTHER]);
  readonly state = signal('ready');
  readonly reload = vi.fn(async () => undefined);
  readonly calls: string[] = [];
  readonly outcomes = new Map<string, DecideOutcome>();
  /** Revision and title the server has now. */
  revision = 1;
  readonly titles = new Map<string, string>();
  loads = 0;
  fails = false;

  find(id: string) { return this.items().find(candidate => candidate.occurrenceId === id) ?? null; }
  hide(hidden: DecideItem) { this.items.update(items => items.filter(candidate => candidate.occurrenceId !== hidden.occurrenceId)); }

  async load(source: DecideItem): Promise<DecideQuestion | null> {
    this.loads++;
    if (this.fails) throw new Error('offline');
    return {
      item: source, kind: 'card', title: this.titles.get(source.occurrenceId) ?? source.title, text: '', facts: [{ label: 'Revision', value: `${this.revision}` }],
      options: [{ id: 'yes', label: 'Yes', text: 'It starts today.' }, { id: 'no', label: 'No' }, { id: 'later', label: 'Later', disabled: true }],
      checks: [], pictures: [], files: [], fileCount: 0,
    };
  }

  async send(question: DecideQuestion, reply: { optionIds: readonly string[] }): Promise<DecideOutcome> {
    this.calls.push(`${question.item.occurrenceId} ${reply.optionIds.join('+')} r${question.facts[0].value}`);
    return this.outcomes.get(question.item.occurrenceId) ?? { kind: 'sent' };
  }
}

describe('RoundAnswersService', () => {
  let server: FakeServer;
  let answers: RoundAnswersService;
  const project = signal({ id: 'P-1' });
  const holders = signal<ReadonlyMap<string, string | null>>(new Map([['quality-lead', 'TMI-4']]));
  const results = () => Object.fromEntries(answers.rows().map(row => [row.id, row.result?.kind ?? null]));

  async function choose(...choices: readonly (readonly [DecideItem, string])[]): Promise<void> {
    for (const [source, option] of choices) {
      await answers.read(source);
      answers.choose(source.occurrenceId, option);
    }
  }

  beforeEach(() => {
    server = new FakeServer();
    project.set({ id: 'P-1' });
    TestBed.configureTestingModule({ providers: [
      provideZonelessChangeDetection(), RoundAnswersService,
      { provide: DecideListService, useValue: server }, { provide: DecideQuestionService, useValue: server },
      { provide: MorningRoundService, useValue: { project, holders } },
    ] });
    answers = TestBed.inject(RoundAnswersService);
  });
  afterEach(() => TestBed.resetTestingModule());

  it('keeps chosen answers on the page and counts what is open per role', async () => {
    expect(answers.rows().map(row => row.id)).toEqual(['card', 'path', 'copy', 'approval']);
    expect(answers.unanswered('chief-of-staff')).toBe(3);
    expect(answers.unanswered('release-manager')).toBe(1);
    await choose([CARD, 'yes'], [PATH, 'later']);
    expect(answers.unanswered('chief-of-staff'), 'an option that is not possible is no answer').toBe(2);
    expect(answers.unsent()).toBe(1);
    answers.choose('card', 'no');
    expect(answers.rows()[0].chosen.map(option => option.id)).toEqual(['no']);
    expect(server.calls, 'nothing is sent before "Send"').toEqual([]);
    answers.clear('card');
    expect(answers.unsent()).toBe(0);
    await answers.send();
    expect(server.calls).toEqual([]);
  });

  it('counts the question of a member on its page and sends it with the others', async () => {
    const asked = item('asked', 'Which test first?', { subjectKind: 'team-member-item', waitingSince: '2026-12-28T07:00:00Z',
      member: { workspaceId: 'ws', instanceId: 'TMI-4', roleId: 'quality-lead', name: 'Jordan', role: 'Quality lead' } });
    server.items.update(items => [...items, asked]);
    expect(answers.unanswered('quality-lead')).toBe(1);
    await choose([CARD, 'yes'], [asked, 'no']);
    expect(answers.unanswered('quality-lead')).toBe(0);
    await answers.send();
    expect(server.calls).toEqual(['card yes r1', 'asked no r1']);
  });

  it('does not read an answered question again, and keeps the answer when the list is read again', async () => {
    await choose([CARD, 'yes']);
    const { loads } = server;
    server.items.update(items => items.map(source => ({ ...source })));
    await answers.read(CARD);
    expect(server.loads).toBe(loads);
    expect(answers.toSend().map(row => row.id)).toEqual(['card']);
  });

  it('sends one after the other, keeps the one that needs the second factor and sends the rest', async () => {
    const target = { action: 'operator-approval.decide', method: 'POST', url: '/api/a', body: {}, sentence: 'You confirm.' } as const;
    server.outcomes.set('card', { kind: 'step-up', target });
    server.outcomes.set('approval', { kind: 'step-up', target });
    await choose([CARD, 'yes'], [PATH, 'no'], [RELEASE, 'yes']);
    let open = 0;
    const send = server.send.bind(server);
    server.send = async (...args) => {
      expect(++open, 'one request at a time').toBe(1);
      await Promise.resolve();
      open--;
      return send(...args);
    };
    await answers.send();
    expect(server.calls).toEqual(['card yes r1', 'path no r1', 'approval yes r1']);
    expect(results()).toEqual({ card: 'waits', path: 'sent', copy: null, approval: 'waits' });
    expect(answers.toConfirm().map(row => row.result)).toEqual([{ kind: 'waits', target }, { kind: 'waits', target }]);
    expect(answers.unsent()).toBe(2);

    // One confirmation covers one answer.
    server.outcomes.clear();
    await answers.confirmed();
    expect(server.calls.slice(3)).toEqual(['card yes r1']);
    expect(results()).toEqual({ card: 'sent', path: 'sent', copy: null, approval: 'waits' });
    await answers.confirmed();
    expect(server.calls.slice(4)).toEqual(['approval yes r1']);
    expect(answers.unsent()).toBe(0);
    expect(server.reload).toHaveBeenCalledTimes(3);
  });

  it('drops the answer to a changed question and shows the new state', async () => {
    server.outcomes.set('card', { kind: 'changed' });
    await choose([CARD, 'yes']);
    server.titles.set('card', 'One cluster or two?');
    await answers.send();
    await vi.waitFor(() => expect(answers.rows()[0].question?.title).toBe('One cluster or two?'));
    expect(answers.rows()[0]).toMatchObject({ chosen: [], result: { kind: 'changed' } });
    expect(answers.unanswered('chief-of-staff')).toBe(3);
    server.outcomes.clear();
    answers.choose('card', 'no');
    await answers.send();
    expect(server.calls).toEqual(['card yes r1', 'card no r1']);
    expect(results()['card']).toBe('sent');
  });

  it('keeps an answer that failed, which can be sent again', async () => {
    server.outcomes.set('card', { kind: 'failed', message: 'The server did not answer.' });
    await choose([CARD, 'yes'], [PATH, 'yes']);
    await answers.send();
    expect(answers.rows()[0]).toMatchObject({ result: { kind: 'failed', message: 'The server did not answer.' }, waiting: true });
    expect(answers.unanswered('chief-of-staff')).toBe(2);
    expect(answers.unsent()).toBe(1);
    server.outcomes.clear();
    await answers.send();
    expect(server.calls).toEqual(['card yes r1', 'path yes r1', 'card yes r1']);
  });

  it('reads the second question of a document again before it sends its answer', async () => {
    await choose([PATH, 'yes'], [COPY, 'no']);
    server.revision = 2;
    await answers.send();
    expect(server.calls).toEqual(['path yes r1', 'copy no r2']);
    expect(results()).toMatchObject({ path: 'sent', copy: 'sent' });
  });

  it('does not send the second answer of a document when its question is another one now, or cannot be read', async () => {
    await choose([PATH, 'yes'], [COPY, 'no']);
    server.titles.set('copy', 'Which copy, and when?');
    await answers.send();
    expect(server.calls).toEqual(['path yes r1']);
    expect(results()).toMatchObject({ path: 'sent', copy: 'changed' });

    await vi.waitFor(() => expect(answers.rows().find(row => row.id === 'copy')?.read).toBe('ready'));
    server.items.update(items => [...items, PATH]);
    answers.choose('copy', 'yes');
    await choose([PATH, 'no']);
    server.fails = true;
    await answers.send();
    expect(server.calls.slice(1)).toEqual(['path no r1']);
    expect(answers.rows().find(row => row.id === 'copy')?.result).toMatchObject({ kind: 'failed' });
  });

  it('says when a question could not be read, and reads it on request', async () => {
    server.fails = true;
    await answers.read(CARD);
    expect(answers.rows()[0].read).toBe('failed');
    server.fails = false;
    await answers.read(CARD);
    expect(answers.rows()[0]).toMatchObject({ read: 'ready', question: { title: 'One cluster?' } });
  });

  it('keeps the answers of another project and still counts them as not sent', async () => {
    await choose([CARD, 'yes']);
    project.set({ id: 'P-2' });
    expect(answers.rows().map(row => row.id)).toEqual(['other', 'approval']);
    expect(answers.unsent()).toBe(1);
    await answers.send();
    expect(server.calls).toEqual([]);
  });

  it('sends nothing more after the person left', async () => {
    await choose([CARD, 'yes'], [PATH, 'no']);
    const send = server.send.bind(server);
    server.send = async (...args) => {
      TestBed.resetTestingModule();
      return send(...args);
    };
    await answers.send();
    expect(server.calls).toEqual(['card yes r1']);
  });
});
