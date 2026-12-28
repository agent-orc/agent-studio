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
    previewOrchestratorChatRecipient: vi.fn(), listOrchestratorChatFollowUps: vi.fn(), sendOrchestratorChatByContext: vi.fn(),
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
    const sent = () => tasks.sendOrchestratorChatByContext.mock.calls.map(call => call[1]);
    const from = (id: string, name: string, to: string) => ({
      text: 'So.', memberInstanceId: id, memberName: name,
      handover: { fromInstanceId: id, toInstanceId: `TMI-${to}`, fromHandle: `@${name}`, toHandle: `@${to}`, toName: to, reason: 'Knows more.', summary: '' },
    });

    it('goes on to two colleagues at most, and only on the tap', async () => {
      await open(rowan, 'Rowan: All is well.');
      expect(fixture.nativeElement.querySelector('h2').textContent).toBe('Ask the team');
      await ask();
      await answer(from('TMI-1', 'Rowan', 'Casey'));
      expect(text('ask-by')).toBe('Answered by Rowan');
      for (const [id, name, next] of [['TMI-Casey', 'Casey', 'Riley'], ['TMI-Riley', 'Riley', 'Sam']]) {
        expect(text('ask-continue')).toBe(`Ask ${name}`);
        const before = sent().length;
        find('ask-continue')!.click();
        await settle();
        expect(sent()).toHaveLength(before + 1);
        expect(sent().at(-1)).toMatchObject({ handover: { turnId: 'r1' }, recipient: undefined, navigationContext: { pageRef: 'apps/morning-round/my-project/all' } });
        await answer(from(id, name, next));
      }
      expect(find('ask-continue')).toBeNull();
      await ask('And now?');
      expect(sent().at(-1)).toMatchObject({ text: 'And now?', recipient: { instanceId: 'TMI-1' } });
      await answer(from('TMI-1', 'Rowan', 'Casey'));
      expect(text('ask-continue'), 'a new question starts over').toBe('Ask Casey');
    });

    it.each([['nobody holds the role', null], ['the chief of staff is paused', { id: 'TMI-9', name: 'Rowan' }]])('asks the Studio chat while %s', async (_, chief) => {
      await open(teamAsked(chief), '');
      expect(text('ask')).toContain('No chief of staff is active in My project. Your question goes to the Studio chat.');
      await ask();
      expect(sent()).toMatchObject([{ recipient: { instanceId: null } }]);
      await answer({ text: 'So.' });
      expect(text('ask-by')).toBe('Answered by the Studio chat');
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
