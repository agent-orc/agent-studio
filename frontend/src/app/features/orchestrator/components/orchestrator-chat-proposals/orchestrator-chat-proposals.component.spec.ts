import { afterEach, describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { OrchestratorChatProposalsComponent, chatDocumentStates, visibleChatProposals } from './orchestrator-chat-proposals.component';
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

  it('opens a created document inline as a Draft; Publish stores a proposal that waits for Approve (CH-8)', () => {
    const created = proposal({
      kind: 'document.create', args: { title: 'Export retention options' }, requiresApproval: false, undoable: true,
      effect: 'Creates the Draft document "Export retention options" in demo.', status: 'executed',
      resultKey: 'DEMO-W7', resultId: 'export-retention-options', resultPath: 'docs/export-retention-options/index.md',
    });
    const { fixture, http, root } = mount([reply('turn1', [created])]);
    const attached: string[] = [];
    fixture.componentInstance.addContext.subscribe(source => attached.push(source.reference.reference));

    http.expectOne('/api/projects/demo/wiki/files/export-retention-options/index.md')
      .flush({ relPath: 'export-retention-options/index.md', content: '# Export retention options\n\nOption A keeps 30 days.' });
    fixture.detectChanges();
    const draft = root.querySelector('[data-testid="orch-chat-document-draft-turn1-1"]') as HTMLElement;
    expect(draft.textContent).toContain('Draft');
    expect(draft.querySelector('[data-testid="orch-chat-document-draft-page"]')?.textContent).toContain('Option A keeps 30 days.');
    expect(root.querySelector('[data-testid="orch-chat-proposal-undo-turn1-1"]')).not.toBeNull();

    (root.querySelector('[data-testid="orch-chat-document-context-turn1-1"]') as HTMLButtonElement).click();
    expect(attached).toEqual(['page:demo/docs/export-retention-options/index.md']);

    (root.querySelector('[data-testid="orch-chat-document-publish-turn1-1"]') as HTMLButtonElement).click();
    const publish = http.expectOne('/api/runner/project:demo/orchestrator-chat/actions');
    expect(publish.request.body).toMatchObject({
      kind: 'document.publish', turnId: 'turn1', args: { document: 'export-retention-options' },
    });
    publish.flush({ contextKey: 'project:demo', proposal: null });

    const waiting = proposal({
      id: 'turn1-publish-1', kind: 'document.publish', origin: 'person', args: { document: 'export-retention-options' },
      effect: 'Publishes DEMO-W7 "Export retention options": moves it from Draft to documented.',
    });
    fixture.componentRef.setInput('turns', [reply('turn1', [created, waiting])]);
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="orch-chat-document-draft-status-turn1-1"]')?.textContent).toContain('Publish needs approval');
    expect(root.querySelector('[data-testid="orch-chat-document-publish-turn1-1"]')).toBeNull();
    expect(root.querySelector('[data-testid="orch-chat-proposal-turn1-publish-1"]')?.textContent).toContain('Needs approval');
    http.verify();
  });

  it('marks a document published once its publish ran, and then offers no Undo', () => {
    const created = proposal({
      kind: 'document.create', args: { title: 'Guide' }, requiresApproval: false, undoable: true, status: 'executed',
      resultKey: 'DEMO-W8', resultId: 'guide', resultPath: 'docs/guide/index.md',
    });
    const published = proposal({
      id: 'turn1-2', kind: 'document.publish', args: { document: 'DEMO-W8' }, status: 'executed', resultId: 'guide',
    });
    const turns = [reply('turn1', [created, published])];
    expect(chatDocumentStates(turns).get('guide')).toBe('published');

    const { http, root } = mount(turns);
    http.expectOne('/api/projects/demo/wiki/files/guide/index.md').flush({ relPath: 'guide/index.md', content: '# Guide' });
    expect(root.querySelector('[data-testid="orch-chat-proposal-undo-turn1-1"]')).toBeNull();
    expect(root.querySelector('[data-testid="orch-chat-document-publish-turn1-1"]')).toBeNull();
    http.verify();
  });
});
