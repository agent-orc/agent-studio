import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { Subject, of, throwError } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { JobsHubClient } from '../../../../../services/jobs-hub-client.service';
import { PublicDemoModeService } from '../../../../../services/public-demo-mode.service';
import { TaskService } from '../../../../../services/task.service';
import { OrchestratorChatActivityService, OrchestratorChatSessionsStore, OrchestratorChatTurnStreamStore, type LiveChatTurn } from '../../../../orchestrator';
import { SubAppLeaveGuard } from '../../../services/sub-app-leave-guard';
import type { RoundProject } from '../../models/round-project';
import { teamAsked, type AskedMember } from '../../models/round-ask';
import { RoundAskService } from '../../services/round-ask.service';
import { RoundAskComponent } from './round-ask';

const project = { id: 'P-1', name: 'My project', segment: 'my-project', workspaceId: 'ws' } as RoundProject;
const member = { id: 'TMI-1', name: 'Jordan', page: 'quality-lead', pageTitle: 'Morning round: Jordan, Quality lead' };
const can = { recipient: null, reason: 'multiple', candidates: [{ instanceId: 'TMI-1' }], unavailable: [] };

describe('RoundAskComponent', () => {
  const ended = new Subject<LiveChatTurn>();
  const readOnly = signal(false);
  const originalHash = window.location.hash;
  const tasks = {
    morningTeamQuestion: vi.fn(), previewOrchestratorChatRecipient: vi.fn(), listOrchestratorChatFollowUps: vi.fn(), sendOrchestratorChatByContext: vi.fn(),
    getOrchestratorChatByContext: vi.fn(), getReferenceStatuses: vi.fn(),
  };
  const sessions = { requestOpen: vi.fn() };
  let fixture: ComponentFixture<RoundAskComponent>;
  const find = (id: string) => (fixture.nativeElement as HTMLElement).querySelector<HTMLElement>(`[data-testid="morning-round-${id}"]`);
  const text = (id: string) => find(id)?.textContent?.trim();

  async function settle(): Promise<void> {
    for (let turn = 0; turn < 3; turn++) {
      await new Promise(resolve => setTimeout(resolve));
      fixture.detectChanges();
    }
  }
  async function open(asked: AskedMember = member, excerpt: string | null = 'Jordan says: All is well.'): Promise<void> {
    fixture = TestBed.createComponent(RoundAskComponent);
    for (const [name, value] of Object.entries({ member: asked, project, excerpt })) fixture.componentRef.setInput(name, value);
    await settle();
  }
  async function ask(question = 'Why?'): Promise<void> {
    const input = find('ask-text') as HTMLTextAreaElement;
    input.value = question;
    input.dispatchEvent(new Event('input'));
    await settle();
    find('ask-send')!.click();
    await settle();
  }
  async function answer(reply: object, status = 'completed'): Promise<void> {
    tasks.getOrchestratorChatByContext.mockReturnValue(of({ turns: [{ id: 'r1', role: 'orchestrator', ...reply }] }));
    ended.next({ contextKey: 'project:My project', turnId: 't1', status, steps: [], messages: [], draft: '', replyTurnId: 'r1', error: null } as unknown as LiveChatTurn);
    await settle();
  }

  beforeEach(() => {
    vi.resetAllMocks();
    readOnly.set(false);
    tasks.previewOrchestratorChatRecipient.mockReturnValue(of(can));
    tasks.listOrchestratorChatFollowUps.mockReturnValue(of({ items: [], runningTurnId: null }));
    tasks.sendOrchestratorChatByContext.mockReturnValue(of({ turnId: 't1' }));
    tasks.getReferenceStatuses.mockReturnValue(of([]));
    TestBed.configureTestingModule({ providers: [
      provideZonelessChangeDetection(), RoundAskService, { provide: TaskService, useValue: tasks },
      { provide: JobsHubClient, useValue: { connected: signal(true) } }, { provide: PublicDemoModeService, useValue: { readOnly } },
      { provide: OrchestratorChatTurnStreamStore, useValue: { ended, begin: vi.fn(), turnsFor: () => [], replayRunning: vi.fn() } },
      { provide: OrchestratorChatActivityService, useValue: { start: vi.fn() } }, { provide: OrchestratorChatSessionsStore, useValue: sessions },
      { provide: SubAppLeaveGuard, useValue: { run: (leave: () => void) => leave() } },
    ] });
  });
  afterEach(() => {
    TestBed.resetTestingModule();
    window.history.replaceState(null, '', window.location.pathname + window.location.search + originalHash);
  });

  it('asks the project chat who can answer, and can ask again after a failed read', async () => {
    tasks.previewOrchestratorChatRecipient.mockReturnValueOnce(throwError(() => new Error('down')));
    await open();
    expect(tasks.previewOrchestratorChatRecipient).toHaveBeenCalledWith('project:My project', '');
    expect(find('ask-text')).toBeNull();
    find('ask-unknown')!.querySelector('button')!.click();
    await settle();
    expect(find('ask-text')).not.toBeNull();
  });

  it('treats an answer of another shape as a failed read', async () => {
    tasks.previewOrchestratorChatRecipient.mockReturnValueOnce(of([]));
    await open();
    expect(find('ask-unknown')).not.toBeNull();
    expect(find('ask-text')).toBeNull();
  });

  it('asks nothing in the public demo', async () => {
    readOnly.set(true);
    await open();
    expect(tasks.previewOrchestratorChatRecipient).not.toHaveBeenCalled();
    expect(text('ask-refusal')).toBe('The public demo takes no questions.');
    expect(find('ask-text')).toBeNull();
  });

  it('marks an answer only with the mark the chat stored', async () => {
    await open();
    await ask();
    expect(find('ask-unmarked')).toBeNull();
    await answer({ text: 'So.', mark: { mark: 'derived', sources: [{ kind: 'goal', ref: 'GOAL-1' }] } });
    expect(text('mark')).toBe('Derived');
    expect(find('ask-unmarked')).toBeNull();
  });

  it.each([['completed', 'So.', true], ['stopped', 'So', false], ['failed', '', false]])('shows for a %s answer without a mark whether it is unmarked', async (status, words, unmarked) => {
    await open();
    await ask();
    await answer({ text: words }, status);
    expect(find('mark')).toBeNull();
    expect(find('ask-unmarked') !== null).toBe(unmarked);
  });

  describe('on the start page', () => {
    const rowan = teamAsked({ id: 'TMI-1', name: 'Rowan' });
    const sent = () => tasks.morningTeamQuestion.mock.calls.map(call => call[1]).filter(Boolean);
    beforeEach(() => {
      tasks.morningTeamQuestion.mockImplementation((_chat, body) => of({ question: body
        ? { id: 'q1', text: body.text, running: true, answers: [{ member: null, status: 'running' }] } : null }));
    });

    it('asks the team once with the excerpt and lets the server run the answers', async () => {
      await open(rowan, 'Rowan: All is well.');
      await ask();
      expect(sent()).toEqual([{ text: 'Why?', navigationContext: {
        pageRef: 'apps/morning-round/my-project/all', pageTitle: 'Morning round: the whole team', pageExcerpt: 'Rowan: All is well.',
      } }]);
      expect(find('ask-send')?.hasAttribute('disabled')).toBe(true);
      expect(tasks.sendOrchestratorChatByContext).not.toHaveBeenCalled();
    });

    it('shows feedback only while asking and keeps edits made during the send', async () => {
      await open(rowan);
      const response = new Subject<object>();
      tasks.morningTeamQuestion.mockReturnValueOnce(response);
      await ask();
      const send = find('ask-send') as HTMLButtonElement;
      expect(send.disabled).toBe(true);
      expect(send.getAttribute('aria-busy')).toBe('true');
      const draft = find('ask-text') as HTMLTextAreaElement;
      draft.value = 'What next?';
      draft.dispatchEvent(new Event('input'));
      response.next({ question: { id: 'q1', text: 'Why?', running: false, answers: [] } });
      await settle();
      expect(draft.value).toBe('What next?');
      expect(send.disabled).toBe(false);
      expect(send.getAttribute('aria-busy')).toBeNull();
    });

    it('discards a delayed snapshot when the user changes projects', async () => {
      const firstRead = new Subject<object>();
      tasks.morningTeamQuestion.mockReturnValueOnce(firstRead);
      await open(rowan);
      expect(find('ask')?.querySelector('sui-loading-surface')).toBeTruthy();
      fixture.componentRef.setInput('project', { ...project, id: 'other', name: 'Other project' });
      await settle();
      firstRead.next({ question: { id: 'late', text: 'Earlier project?', running: true, answers: [] } });
      await settle();
      expect(text('ask')).not.toContain('Earlier project?');
      expect(find('ask')?.querySelector('sui-loading-surface')).toBeNull();
    });

    it('keeps the typed question after a refusal', async () => {
      await open(rowan);
      tasks.morningTeamQuestion.mockReturnValue(throwError(() => new Error('Offline')));
      await ask();
      expect((find('ask-text') as HTMLTextAreaElement).value).toBe('Why?');
      expect(find('ask')?.querySelector('[role=alert]')).toBeTruthy();
    });

    it('restores a completed Studio answer and asks a skipped member by the question id', async () => {
      tasks.morningTeamQuestion.mockReturnValue(of({ question: { id: 'q1', text: 'Where?', running: false, answers: [
        { member: null, status: 'completed', text: 'Here.' },
        { member: { instanceId: 'TMI-4', name: 'Jordan' }, status: 'skipped', reason: 'No tests changed.' },
      ] } }));
      await open(teamAsked(null), '');
      expect(text('ask')).toContain('Studio chat');
      expect(text('ask')).toContain('No tests changed.');
      const button = Array.from(fixture.nativeElement.querySelectorAll('button') as NodeListOf<HTMLButtonElement>)
        .find(action => action.textContent.trim() === 'Ask Jordan too');
      button!.click();
      await settle();
      expect(sent()).toEqual([{ questionId: 'q1', askInstanceId: 'TMI-4' }]);
    });

    it('sends nothing before the round is read', async () => {
      await open(rowan, null);
      await ask();
      expect(sent()).toEqual([]);
      fixture.componentRef.setInput('excerpt', 'Read.');
      await settle();
      find('ask-send')!.click();
      await settle();
      expect(sent()).toMatchObject([{ navigationContext: { pageExcerpt: 'Read.' } }]);
    });
  });

  it('opens the project chat beside the board of the project', async () => {
    await open();
    await ask();
    find('ask-chat')!.click();
    expect(sessions.requestOpen).toHaveBeenCalledWith('project:My project');
    expect(window.location.hash).toContain('/projects/P-1/board');
  });
});
