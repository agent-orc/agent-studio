import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { By } from '@angular/platform-browser';
import { provideRouter } from '@angular/router';
import { ChatComponent } from 'coding-agent-chat/composer';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { ChatRecipientMember, ChatRecipientResponse } from '../../models/orchestrator.model';
import { OrchestratorPanelStateService } from '../../state/orchestrator-panel-state.service';
import { OrchestratorSideSheetComponent } from './orchestrator-side-sheet.component';
import { RECIPIENT_PREVIEW_DEBOUNCE_MS } from './orchestrator-side-sheet.recipient';

const ROUTE = '/api/runner/project:demo-project/orchestrator-chat';
const quinn: ChatRecipientMember = { instanceId: 'quality-demo', handle: '@quinn-demo', name: 'Quinn', role: 'Quality lead' };
const mara: ChatRecipientMember = { instanceId: 'docs-demo', handle: '@mara-demo', name: 'Mara Lind', role: 'Docs lead' };
const ops: ChatRecipientMember = { instanceId: 'ops-demo', handle: '@ops-demo', name: 'Ops', role: 'Operations' };

/** TM-5: the side sheet shows who answers before sending and lets the person change it. */
describe('OrchestratorSideSheetComponent recipient', () => {
  beforeEach(() => {
    sessionStorage.removeItem('atp.studio.orchestratorOpen.v1');
    // RxJS checks elapsed time with Date.now() and schedules the debounce on an interval.
    vi.useFakeTimers({ toFake: ['Date', 'setInterval', 'clearInterval'] });
  });
  afterEach(() => {
    try {
      TestBed.resetTestingModule();
    } finally {
      vi.useRealTimers();
    }
  });

  async function makeFixture() {
    await TestBed.configureTestingModule({
      imports: [OrchestratorSideSheetComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(OrchestratorSideSheetComponent);
    fixture.componentRef.setInput('projects', ['demo-project']);
    fixture.componentRef.setInput('composerContext', { project: 'demo-project', surface: 'Board' });
    fixture.componentInstance.activeProject.set('demo-project');
    // The preview runs only while the sheet is open.
    TestBed.inject(OrchestratorPanelStateService).setOpen(true);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    // Opening reads the transcript; the composer stays locked until it arrives.
    http.expectOne(ROUTE).flush({ project: 'demo-project', turns: [] });
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const chat = fixture.debugElement.query(By.directive(ChatComponent));
    return { fixture, root, http, chat: chat.injector.get(ChatComponent), host: chat.nativeElement as HTMLElement };
  }

  type Fixture = Awaited<ReturnType<typeof makeFixture>>;

  /** Run the draft effect before advancing the debounce clock. */
  async function preview({ fixture, http }: Fixture, text: string, response: ChatRecipientResponse) {
    fixture.detectChanges();
    vi.advanceTimersByTime(RECIPIENT_PREVIEW_DEBOUNCE_MS);
    const request = http.expectOne(`${ROUTE}/recipient`);
    expect(request.request.body).toEqual({ text });
    request.flush(response);
    fixture.detectChanges();
    await fixture.whenStable();
  }

  function type({ root }: Fixture, text: string) {
    const input = root.querySelector<HTMLTextAreaElement>('[data-testid="chat-input"]')!;
    input.value = text;
    input.dispatchEvent(new Event('input', { bubbles: true }));
  }

  const chipText = (root: HTMLElement) => ({
    who: root.querySelector('[data-testid="chat-recipient-label"]')?.textContent?.trim(),
    reason: root.querySelector('[data-testid="chat-recipient-reason"]')?.textContent?.replace(/\s+/g, ' ').trim(),
  });

  it('shows a renamed member as To @new · was @old', async () => {
    const t = await makeFixture();
    type(t, 'Ask @quality-demo about it');
    await preview(t, 'Ask @quality-demo about it',
      { recipient: quinn, reason: 'alias', candidates: [quinn], aliasOf: '@quinn-demo' });

    expect(chipText(t.root)).toEqual({ who: '@quinn-demo', reason: '· was @quality-demo' });
    expect(t.host.classList).not.toContain('is-recipient-warning');
  });

  it('shows a retired member in warning tone with its successor, or with the Studio chat without one', async () => {
    const t = await makeFixture();
    type(t, '@mara-demo please check');
    await preview(t, '@mara-demo please check', {
      recipient: quinn, reason: 'retired-successor', retired: mara, successor: quinn, candidates: [quinn],
      unavailable: [{ member: mara, reason: 'retired' }],
    });
    expect(chipText(t.root)).toEqual({ who: '@quinn-demo', reason: '· @mara-demo is retired · @quinn-demo took over' });
    expect(t.host.classList).toContain('is-recipient-warning');

    type(t, '@mara-demo please check again');
    await preview(t, '@mara-demo please check again', {
      recipient: null, reason: 'retired', retired: mara, candidates: [],
      unavailable: [{ member: mara, reason: 'retired' }],
    });
    expect(chipText(t.root)).toEqual({ who: 'Studio chat', reason: '· @mara-demo is retired' });
    expect(t.host.classList).toContain('is-recipient-warning');
  });

  it('treats a reply without candidates as no preview instead of failing the page', async () => {
    const t = await makeFixture();
    await preview(t, '', [] as unknown as ChatRecipientResponse);

    expect(t.chat.mentionCandidates()).toEqual([]);
    type(t, 'Who answers?');
    await preview(t, 'Who answers?', { recipient: quinn, reason: 'coverage', candidates: [quinn] });
    expect(chipText(t.root).who).toBe('@quinn-demo');
  });

  it('offers covering members in the @ list and disables the others with their reason', async () => {
    const t = await makeFixture();
    await preview(t, '', {
      recipient: quinn, reason: 'coverage', candidates: [quinn], unavailable: [{ member: ops, reason: 'paused' }],
    });

    expect(t.chat.mentionCandidates()).toEqual([
      expect.objectContaining({ id: 'quality-demo', handle: 'quinn-demo', name: 'Quinn', role: 'Quality lead', kind: 'agent' }),
      expect.objectContaining({ id: 'ops-demo', handle: 'ops-demo', disabledReason: 'Paused' }),
    ]);
    expect(chipText(t.root)).toEqual({ who: '@quinn-demo', reason: '· covers this project' });
  });

  it('sends the next message to the Studio chat once it is chosen in the chip, and only that message', async () => {
    const t = await makeFixture();
    await preview(t, '', { recipient: quinn, reason: 'coverage', candidates: [quinn] });

    t.root.querySelector<HTMLButtonElement>('[data-testid="chat-recipient-chip"]')!.click();
    t.fixture.detectChanges();
    t.root.querySelector<HTMLButtonElement>('[data-testid="chat-recipient-option-studio-chat"]')!.click();
    t.fixture.detectChanges();
    expect(chipText(t.root)).toEqual({ who: 'Studio chat', reason: '· chosen for the next message' });

    await t.fixture.componentInstance.onSubmit({ text: 'What is happening?', attachments: [] });
    const send = t.http.expectOne(`${ROUTE}/turns`);
    expect(send.request.body.recipient).toEqual({ instanceId: null });
    send.flush({ turnId: 't1', contextKey: 'project:demo-project', status: 'running', acceptedAt: new Date().toISOString() });
    t.fixture.detectChanges();
    expect(chipText(t.root).who).toBe('@quinn-demo');

    await t.fixture.componentInstance.onSubmit({ text: 'And now?', attachments: [] });
    expect(t.http.match(`${ROUTE}/turns`).at(-1)!.request.body.recipient).toBeUndefined();
  });

  it('switches to a member once its @ mention is completed and drops the choice when another handle is typed', async () => {
    const t = await makeFixture();
    await preview(t, '', { recipient: null, reason: 'multiple', candidates: [quinn, mara] });
    expect(chipText(t.root)).toEqual({ who: 'Studio chat', reason: '· 2 members cover this project' });

    t.chat.draftText = 'Ask @mara-demo ';
    t.chat.mentionInserted.emit({ participantId: mara.instanceId });
    t.fixture.detectChanges();
    expect(chipText(t.root)).toEqual({ who: '@mara-demo', reason: '· chosen for the next message' });

    type(t, 'Ask @quinn-demo instead');
    t.fixture.detectChanges();
    expect(chipText(t.root).who).toBe('Studio chat');
    await t.fixture.componentInstance.onSubmit({ text: 'Ask @quinn-demo instead', attachments: [] });
    expect(t.http.expectOne(`${ROUTE}/turns`).request.body.recipient).toBeUndefined();
  });
});
