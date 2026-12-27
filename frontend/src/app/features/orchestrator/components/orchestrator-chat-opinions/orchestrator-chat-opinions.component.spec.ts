import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting, type TestRequest } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { ChatOpinionGroup, OrchestratorChatTurn } from '../../models/orchestrator.model';
import { OrchestratorSideSheetComponent } from '../orchestrator-side-sheet/orchestrator-side-sheet.component';
import { answersForOpinion, currentOpinionGroups } from './orchestrator-chat-opinions.component';

const CONTEXT = 'project:demo-project';
const ROUTE = '/api/runner/project:demo-project/orchestrator-chat';
const member = (id: string, name: string) => ({ instanceId: id, handle: `@${name.toLowerCase()}`, name, role: 'Reviewer' });
const TURNS: OrchestratorChatTurn[] = [
  { id: 'q1', ts: '2026-12-21T10:00:00Z', role: 'user', text: 'Ship it?' },
  { id: 'a1', ts: '2026-12-21T10:00:02Z', role: 'orchestrator', text: 'Yes.', memberInstanceId: 'm-1', memberHandle: '@avery' },
];
const PREVIEW = {
  member: member('m-1', 'Avery'), giver: member('m-2', 'Blake'), disputeDecider: member('m-3', 'Casey'),
  minTurns: 1, maxTurns: 2, estimatedCost: { min: 0.04, max: 0.08, currency: 'USD' }, unavailable: null,
};

function group(change: Partial<ChatOpinionGroup> = {}): ChatOpinionGroup {
  const verdict = { position: 'Ship.', stance: 'yes' as const };
  return {
    decisionId: 'DEC-DF-1', kind: 'answer', questionTurnId: 'q1', answerTurnId: 'a1', question: 'Ship it?',
    at: '2026-12-21T10:00:01Z', state: 'done', outcome: 'agree', decision: null, choice: 'yes', expectedSteps: 5,
    minTurns: 2, maxTurns: 3, canOverride: true, options: [{ id: 'yes', label: 'Yes' }, { id: 'no', label: 'No' }],
    opinions: [
      { role: 'first', turnId: 'a1', member: PREVIEW.member, text: 'Yes.', status: 'done', blind: false, verdict },
      { role: 'second-opinion', turnId: 'o1', member: PREVIEW.giver, text: 'Yes.', status: 'done', blind: true, verdict },
    ],
    ...change,
  };
}

describe('second opinions in the side sheet (AGT-5103)', () => {
  beforeEach(() => sessionStorage.removeItem('atp.studio.orchestratorOpen.v1'));

  async function mount(groups: ChatOpinionGroup[] = []) {
    await TestBed.configureTestingModule({
      imports: [OrchestratorSideSheetComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(OrchestratorSideSheetComponent);
    fixture.componentRef.setInput('projects', ['demo-project']);
    fixture.componentRef.setInput('composerContext', { project: 'demo-project', surface: 'Board' });
    fixture.componentInstance.activeProject.set('demo-project');
    fixture.componentInstance.turns.set(TURNS);
    fixture.componentInstance.opinionGroups.set(groups);
    fixture.detectChanges();
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    const root = fixture.nativeElement as HTMLElement;
    const get = <T extends HTMLElement>(id: string) => root.querySelector<T>(`[data-testid="${id}"]`);
    const click = (id: string) => { get<HTMLButtonElement>(id)!.click(); fixture.detectChanges(); };
    const reply = (path: string, body: object) => {
      const request = http.expectOne(ROUTE + path);
      request.flush(body);
      fixture.detectChanges();
      return request.request.body;
    };
    return { fixture, http, get, click, reply };
  }

  it('states the turn count and cost before it starts, and starts only on confirmation', async () => {
    const { http, get, click, reply } = await mount();
    click('orch-chat-second-opinion');
    expect(get('orch-chat-second-opinion')?.getAttribute('aria-busy')).toBe('true');
    expect(reply('/opinions/preview', PREVIEW)).toEqual({ turnId: 'a1' });
    expect(get('orch-chat-opinion-estimate')?.textContent)
      .toContain('Starts 1 member turn, or 2 if the verdicts differ. Estimated cost: $0.04 to $0.08.');
    http.expectNone(`${ROUTE}/opinions`);
    click('orch-chat-opinion-start');
    expect(reply('/opinions', { contextKey: CONTEXT, decisionId: 'DEC-DF-1' })).toEqual({ turnId: 'a1' });
  });

  it('says when the cost is not available', async () => {
    const { get, click, reply } = await mount();
    click('orch-chat-second-opinion');
    reply('/opinions/preview', { ...PREVIEW, disputeDecider: null, maxTurns: 1, estimatedCost: null });
    expect(get('orch-chat-opinion-estimate')?.textContent).toContain('Starts 1 member turn. Estimated cost: not available.');
  });

  it('takes /second-opinion for the latest answer and asks nothing as a normal message', async () => {
    const { fixture, http, get, reply } = await mount();
    await fixture.componentInstance.onSubmit({ text: '/second-opinion', attachments: [] });
    expect(reply('/opinions/preview', PREVIEW)).toEqual({ turnId: 'a1' });
    expect(get('orch-chat-opinion-start')).not.toBeNull();
    http.expectNone(`${ROUTE}/turns`);
  });

  it('asks both members with the full send body and streams the first answer', async () => {
    const { fixture, http, click, reply } = await mount();
    await fixture.componentInstance.onSubmit({ text: '/second-opinion Which database fits?', attachments: [] });
    expect(reply('/opinions/preview', { ...PREVIEW, minTurns: 2, maxTurns: 3 })).toMatchObject({ text: 'Which database fits?' });
    click('orch-chat-opinion-start');
    let send!: TestRequest;
    await vi.waitFor(() => { send = http.expectOne(`${ROUTE}/opinions/ask`); });
    expect(send.request.body.text).toBe('Which database fits?');
    expect(send.request.body.contextEnvelope).toBeTruthy();
    send.flush({ contextKey: CONTEXT, decisionId: 'DEC-DF-2', turnId: 'turn-1' });
    http.expectOne(request => request.url === `${ROUTE}/turns/turn-1/events`);
    http.expectNone(`${ROUTE}/turns`);
  });

  it('returns the question to the composer when no giver exists, and starts no turn', async () => {
    const { fixture, http, reply } = await mount();
    await fixture.componentInstance.onSubmit({ text: '/second-opinion Which database fits?', attachments: [] });
    reply('/opinions/preview', { ...PREVIEW, giver: null, unavailable: 'The team file names no second-opinion giver.' });
    let send!: TestRequest;
    await vi.waitFor(() => { send = http.expectOne(`${ROUTE}/opinions/ask`); });
    send.flush({ contextKey: CONTEXT, decisionId: null, notice: 'The team file names no second-opinion giver.' });
    expect(fixture.componentInstance.sending()).toBe(false);
    expect(fixture.componentInstance.liveTurns()).toEqual([]);
    expect(fixture.componentInstance['composer']()?.draftText).toBe('Which database fits?');
  });

  it('sends the owner choice with its reason and the steps it was based on', async () => {
    const { fixture, get, click, reply } = await mount([group()]);
    click('orch-chat-opinion-override');
    const save = get<HTMLButtonElement>('orch-chat-opinion-override-save')!;
    expect(save.disabled).toBe(true);
    const reason = get<HTMLTextAreaElement>('orch-chat-opinion-reason')!;
    reason.value = ' The gap is known. ';
    reason.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    click('orch-chat-opinion-override-save');
    expect(save.getAttribute('aria-busy')).toBe('true');
    expect(reply('/opinions/DEC-DF-1/override', { contextKey: CONTEXT, decisionId: 'DEC-DF-1' }))
      .toEqual({ expectedSteps: 5, choice: 'no', reason: 'The gap is known.' });
  });

  it('offers only stored member answers that have no finished exchange', () => {
    const failed: OrchestratorChatTurn = { ...TURNS[1], id: 'a2', errorMessage: 'Failed' };
    const opinion: OrchestratorChatTurn = { ...TURNS[1], id: 'o1', opinion: { role: 'second-opinion', questionTurnId: 'q1', turns: 2 } };
    expect(answersForOpinion([...TURNS, failed, opinion], []).map(turn => turn.id)).toEqual(['a1']);
    expect(answersForOpinion(TURNS, [group()])).toEqual([]);
    // The giver gave no verdict, so the same answer can be asked about again.
    expect(answersForOpinion(TURNS, [group({ outcome: 'pending' })])).toHaveLength(1);
  });

  it('keeps earlier exchanges that still wait for someone', () => {
    const open = group({ decisionId: 'DEC-1', choice: null, outcome: 'dissent' });
    const settled = group({ decisionId: 'DEC-2' });
    expect(currentOpinionGroups([open, settled, group({ decisionId: 'DEC-3' })]).map(item => item.decisionId)).toEqual(['DEC-1', 'DEC-3']);
  });
});
