import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { CardChatView } from '../../../../models/card-focus.model';
import type { CardStatement } from '../../../../models/card-team.model';
import type { ChatRecipientMember, ChatRecipientResponse } from '../../models/orchestrator.model';
import { CardChatService } from '../../../../services/card-chat.service';
import { OrchestratorPanelStateService } from '../../state/orchestrator-panel-state.service';
import { OrchestratorSideSheetComponent } from './orchestrator-side-sheet.component';
import { RECIPIENT_PREVIEW_DEBOUNCE_MS } from './orchestrator-side-sheet.recipient';

const ROUTE = '/api/runner/task:demo-project/FIX-20/orchestrator-chat';
const riley: ChatRecipientMember = { instanceId: 'riley', handle: '@riley', name: 'Riley', role: 'Review', roleId: 'review-lead' };
const quinn: ChatRecipientMember = { instanceId: 'quinn', handle: '@quinn', name: 'Quinn', role: 'Quality lead', roleId: 'quality-lead' };
const TEAM: ChatRecipientResponse = { recipient: riley, reason: 'multiple', candidates: [riley, quinn] };
const VIEW: CardChatView = {
  taskKey: 'FIX-20', taskId: 'card-20', watchPath: '/tmp/fixture', running: false, tab: 'tests',
  focus: { kind: 'tab', tab: 'tests' }, about: 'Tests', roleId: 'quality-lead', questions: ['What is not tested?', 'Did a test fail?'], opening: [], askAboutWholeCard: () => undefined,
};

/** AGT-5860: the side sheet beside a card page. */
describe('OrchestratorSideSheetComponent beside a card', () => {
  beforeEach(() => {
    localStorage.clear();
    vi.useFakeTimers({ toFake: ['Date', 'setInterval', 'clearInterval'] });
  });
  afterEach(() => {
    try {
      TestBed.resetTestingModule();
    } finally {
      vi.useRealTimers();
    }
  });

  async function open(view: Partial<CardChatView> = {}, turns: unknown[] = []) {
    await TestBed.configureTestingModule({
      imports: [OrchestratorSideSheetComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(OrchestratorSideSheetComponent);
    fixture.componentRef.setInput('projects', ['demo-project']);
    fixture.componentRef.setInput('composerContext',
      { project: 'demo-project', surface: 'Task', taskKey: 'FIX-20', taskId: 'card-20', taskTitle: 'Demo', taskWatchPath: '/tmp/fixture' });
    const page = signal<CardChatView | null>({ ...VIEW, ...view });
    TestBed.inject(CardChatService).connect(page);
    TestBed.inject(OrchestratorPanelStateService).setOpen(true);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(ROUTE).flush({ project: 'demo-project', turns });
    fixture.detectChanges();
    vi.advanceTimersByTime(RECIPIENT_PREVIEW_DEBOUNCE_MS);
    http.expectOne(`${ROUTE}/recipient`).flush(TEAM);
    fixture.detectChanges();
    await fixture.whenStable();
    const root = fixture.nativeElement as HTMLElement;
    const texts = (testid: string) => [...root.querySelectorAll(`[data-testid="${testid}"]`)].map(el => el.textContent?.replace(/\s+/g, ' ').trim());
    const settle = async () => { fixture.detectChanges(); await fixture.whenStable(); fixture.detectChanges(); };
    return { fixture, page, http, root, texts, settle, sheet: fixture.componentInstance };
  }

  const choose = async (t: Awaited<ReturnType<typeof open>>, id: string) => {
    t.root.querySelector<HTMLButtonElement>('[data-testid="card-chat-recipient"]')!.click();
    await t.settle();
    document.querySelector<HTMLElement>(`[data-testid="card-chat-recipients-item-${id}"]`)!.click();
    await t.settle();
  };
  const continues = (http: HttpTestingController) => http.match(request => /\/(start|stop|continue)$/.test(new URL(request.url, 'http://x').pathname));

  it('begins an empty conversation with the statements of the team and stores none of them', async () => {
    const opening: CardStatement[] = [{ roleId: 'quality-lead', role: 'Quality lead', memberId: 'quinn', name: 'Quinn', portraitUrl: null, state: 'objection',
      objections: 1, headline: 'One condition is open.', text: 'It has no test.', source: { label: 'Review round 1', at: null }, revision: '1' }];
    const t = await open({ opening });
    expect(t.texts('card-chat-opening-quality-lead')[0]).toContain('One condition is open.');
    expect(t.sheet.turns()).toEqual([]);
    TestBed.resetTestingModule();

    const written = await open({ opening }, [{ id: 'one', ts: '2026-12-28T10:00:00Z', role: 'user', text: 'Why?' }]);
    expect(written.texts('card-chat-opening')).toEqual([]);
  });

  it('addresses the member the card page asked for, on that card only', async () => {
    const t = await open();
    const chat = TestBed.inject(CardChatService);
    chat.ask('riley');
    await t.settle();
    expect(t.texts('card-chat-recipient-name')).toEqual(['Riley, Review lead']);
    expect(chat.asked()).toBeNull();

    chat.ask('quinn');
    t.page.set({ ...VIEW, taskKey: 'FIX-21' });
    await t.settle();
    expect(chat.asked()).toEqual({ taskKey: 'FIX-20', memberId: 'quinn' });
  });

  it('sends a suggested question to the named member with what it is about, and then stops offering it', async () => {
    const t = await open();
    expect(t.texts('card-chat-recipient-name')).toEqual(['Quinn, Quality lead']);
    expect(t.texts('card-chat-question')).toEqual(VIEW.questions);

    t.root.querySelector<HTMLButtonElement>('[data-testid="card-chat-question"]')!.click();
    await vi.waitFor(() => t.http.expectOne(`${ROUTE}/turns`).flush({ turnId: 't1' }));
    await t.settle();
    expect(t.texts('card-chat-question')).toEqual(['Did a test fail?']);
    expect(continues(t.http)).toEqual([]);
  });

  it('puts recipient and focus into the send body', async () => {
    const t = await open();
    await t.sheet.onSubmit({ text: 'Why?', attachments: [] });
    const body = t.http.expectOne(`${ROUTE}/turns`).request.body;
    expect(body.recipient).toEqual({ instanceId: 'quinn' });
    expect(body.contextEnvelope.focus).toEqual(VIEW.focus);
  });

  it('leaves the focus out when the question is about the whole card', async () => {
    const t = await open({ focus: null, about: null });
    expect(t.texts('card-chat-about')).toEqual(['About the whole card']);
    await t.sheet.onSubmit({ text: 'Why?', attachments: [] });
    expect(t.http.expectOne(`${ROUTE}/turns`).request.body.contextEnvelope).not.toHaveProperty('focus');
  });

  it('does not offer a question that stands in the conversation', async () => {
    const t = await open({}, [{ id: 'u1', ts: '2026-12-20T09:00:00Z', role: 'user', text: 'Did a test fail?' }]);
    expect(t.texts('card-chat-question')).toEqual(['What is not tested?']);
  });

  it('keeps a chosen recipient for the card on another tab', async () => {
    const t = await open();
    await choose(t, 'riley');
    expect(t.texts('card-chat-recipient-name')).toEqual(['Riley, Review lead']);
    t.page.set({ ...VIEW, tab: 'cost', roleId: 'cost-controller' });
    await t.settle();
    expect(t.texts('card-chat-recipient-name')).toEqual(['Riley, Review lead']);
  });

  it('hands a message for the running Agent to its run', async () => {
    const t = await open({ running: true });
    await choose(t, 'card-agent');
    await t.sheet.onSubmit({ text: 'Keep the old name', attachments: [] });
    const [call, ...more] = continues(t.http);
    expect(more).toEqual([]);
    expect(call.request.body).toMatchObject({ mode: 'steer', prompt: 'Keep the old name' });
    call.flush({ status: 'queued' });
    await t.settle();
    expect(t.root.textContent).toContain('The Agent has your message');
    t.http.expectNone(`${ROUTE}/turns`);
  });

  it('starts a round for an idle Agent only after the button and the confirmation', async () => {
    const t = await open({ focus: { kind: 'line', tab: 'code', path: 'src/a.cs', line: 4, commit: 'abc' } });
    const confirm = vi.spyOn(TestBed.inject(ConfirmDialogService), 'confirm').mockResolvedValueOnce(false).mockResolvedValueOnce(true);
    await choose(t, 'card-agent');
    await t.sheet.onSubmit({ text: 'Rename it', attachments: [] });
    await t.settle();
    const button = () => [...t.root.querySelectorAll<HTMLButtonElement>('.sheet__event-action')].find(item => item.textContent?.trim() === 'Start a new round with it');
    expect(continues(t.http)).toEqual([]);

    button()!.click();
    await t.settle();
    expect(continues(t.http)).toEqual([]);

    button()!.click();
    await t.settle();
    const [call] = continues(t.http);
    expect(call.request.body).toMatchObject({ mode: 'continue', prompt: 'Rename it\n\nAbout src/a.cs, line 4 (commit abc).' });
    call.flush({ error: 'You may not continue this card.' }, { status: 403, statusText: 'Forbidden' });
    await t.settle();
    expect(confirm).toHaveBeenCalledTimes(2);
    expect(button()).toBeUndefined();
    expect(t.root.textContent).toContain('You may not continue this card.');
  });

  it('says that the Agent takes no pictures instead of dropping them', async () => {
    const t = await open({ running: true });
    await choose(t, 'card-agent');
    await t.sheet.onSubmit({ text: 'Look', attachments: [{ id: 'p', alt: 'shot.png', previewUrl: 'data:,' }] as never });
    await t.settle();
    expect(continues(t.http)).toEqual([]);
    expect(t.root.textContent).toContain('Not sent to the Agent');
  });
});
