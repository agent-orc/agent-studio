import { afterEach, describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { OrchestratorChatProposalsComponent, visibleChatProposals } from './orchestrator-chat-proposals.component';
import type { ChatActionProposal, OrchestratorChatTurn } from '../../models/orchestrator.model';

function proposal(overrides: Partial<ChatActionProposal>): ChatActionProposal {
  return {
    id: 'turn1-1', contextKey: 'project:demo', project: 'demo', turnId: 'turn1', origin: 'model',
    kind: 'card.move', args: { card: 'DEMO-1', lane: '2-ready' }, rationale: 'It is ready.',
    effect: 'Moves DEMO-1 "Card" from 0-backlog to 2-ready.', requiresApproval: true, undoable: false,
    status: 'proposed', createdAt: '2026-12-14T10:00:00Z', ...overrides,
  };
}

function reply(id: string, proposals: ChatActionProposal[]): OrchestratorChatTurn {
  return { id, ts: '2026-12-14T10:00:00Z', role: 'orchestrator', text: 'Answer', proposals };
}

function mount(turns: OrchestratorChatTurn[]) {
  TestBed.configureTestingModule({
    imports: [OrchestratorChatProposalsComponent],
    providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
  });
  const fixture = TestBed.createComponent(OrchestratorChatProposalsComponent);
  fixture.componentRef.setInput('turns', turns);
  fixture.componentRef.setInput('contextKey', 'project:demo');
  fixture.detectChanges();
  return { fixture, http: TestBed.inject(HttpTestingController), root: fixture.nativeElement as HTMLElement };
}

describe('OrchestratorChatProposalsComponent', () => {
  afterEach(() => TestBed.resetTestingModule());

  it('shows a move as an approval block with its effect and runs it only on Approve', () => {
    const { fixture, http, root } = mount([reply('turn1', [proposal({})])]);
    let changed = 0;
    fixture.componentInstance.changed.subscribe(() => changed++);

    expect(root.querySelector('[data-testid="orch-chat-proposal-effect"]')?.textContent)
      .toContain('from 0-backlog to 2-ready');
    expect(root.textContent).toContain('Needs approval');
    http.expectNone(() => true);

    (root.querySelector('[data-testid="orch-chat-proposal-approve-turn1-1"]') as HTMLButtonElement).click();
    const request = http.expectOne('/api/runner/project:demo/orchestrator-chat/proposals/turn1-1/approve');
    expect(request.request.method).toBe('POST');
    request.flush({ contextKey: 'project:demo', proposal: proposal({ status: 'executed' }) });
    expect(changed).toBe(1);
    http.verify();
  });

  it('offers a Backlog create as a one-click draft without an approval block, then Undo', () => {
    const draft = proposal({
      kind: 'card.create', args: { title: 'Chat drafted card' }, requiresApproval: false, undoable: true,
      effect: 'Creates card "Chat drafted card" in 0-backlog of demo.',
    });
    const { fixture, http, root } = mount([reply('turn1', [draft])]);

    expect(root.querySelector('[data-testid="orch-chat-proposal-effect"]')).toBeNull();
    expect(root.textContent).toContain('Create card: Chat drafted card');
    const create = root.querySelector('[data-testid="orch-chat-proposal-approve-turn1-1"]') as HTMLButtonElement;
    expect(create.textContent?.trim()).toBe('Create card');
    create.click();
    http.expectOne('/api/runner/project:demo/orchestrator-chat/proposals/turn1-1/approve')
      .flush({ contextKey: 'project:demo', proposal: { ...draft, status: 'executed' } });

    fixture.componentRef.setInput('turns', [reply('turn1', [{
      ...draft, status: 'executed', resultKey: 'DEMO-23', resultId: 'chat-drafted-card',
    }])]);
    fixture.detectChanges();
    expect(root.textContent).toContain('Done: DEMO-23');
    (root.querySelector('[data-testid="orch-chat-proposal-undo-turn1-1"]') as HTMLButtonElement).click();
    http.expectOne('/api/runner/project:demo/orchestrator-chat/proposals/turn1-1/undo')
      .flush({ contextKey: 'project:demo', proposal: null });
    http.verify();
  });

  it('shows a refusal and keeps the latest reply plus earlier waiting proposals', () => {
    const turns = [
      reply('turn1', [proposal({ id: 'turn1-1' }), proposal({ id: 'turn1-2', status: 'rejected' })]),
      reply('turn2', [proposal({
        id: 'turn2-1', turnId: 'turn2', status: 'failed', effect: '',
        error: 'A chat proposal cannot move a card to 6-completed. Acceptance stays a Human Review decision.',
      })]),
    ];
    expect(visibleChatProposals(turns).map(item => item.id)).toEqual(['turn1-1', 'turn2-1']);

    const { root } = mount(turns);
    expect(root.querySelector('[role="alert"]')?.textContent).toContain('cannot move a card to 6-completed');
    expect(root.querySelector('[data-testid="orch-chat-proposal-approve-turn2-1"]')).toBeNull();
  });
});
