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
import { RoundAskService } from '../../services/round-ask.service';
import { RoundAskComponent } from './round-ask';

const project = { id: 'P-1', name: 'My project', segment: 'my-project', workspaceId: 'ws' } as RoundProject;
const member = { id: 'TMI-1', name: 'Jordan', roleId: 'quality-lead', roleTitle: 'Quality lead' };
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
  async function open(): Promise<void> {
    fixture = TestBed.createComponent(RoundAskComponent);
    for (const [name, value] of Object.entries({ member, project, sentence: 'All is well.', opened: [] })) fixture.componentRef.setInput(name, value);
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

  it('opens the project chat beside the board of the project', async () => {
    await open();
    await ask();
    find('ask-chat')!.click();
    expect(sessions.requestOpen).toHaveBeenCalledWith('project:My project');
    expect(window.location.hash).toContain('/projects/P-1/board');
  });
});
