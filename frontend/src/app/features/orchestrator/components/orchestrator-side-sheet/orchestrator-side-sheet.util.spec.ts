import { describe, expect, it } from 'vitest';
import {
  buildOrchestratorConversationEvents,
  contextFreshnessTone,
  resolveAttachmentUrl,
  sameOrchestratorChatTurns,
  settleLocalTurns,
  suppressLocalDuplicates,
} from './orchestrator-side-sheet.util';
import { buildDemoEvents } from './orchestrator-side-sheet.demo-events';
import { parseBugHashtags } from './orchestrator-side-sheet.bug-directive';
import type { OrchestratorChatTurn } from '../../../../features/orchestrator';
import type { ChatEvent } from 'coding-agent-chat/core';
import type { LiveChatTurn } from '../../state/orchestrator-chat-turn-stream.store';

/**
 * Direct coverage for the pure helpers extracted out of the side-sheet
 * controller (MC-2 controller split). These used to be module-private
 * functions exercised only through the component; pulling them into a
 * util file made them unit-addressable, so pin them here.
 */
describe('orchestrator-side-sheet.util', () => {
  describe('contextFreshnessTone', () => {
    const base = { refreshing: false, error: false, loading: false, hasDigest: false };
    it('maps every freshness state onto a status tone', () => {
      expect(contextFreshnessTone({ ...base, refreshing: true, hasDigest: true })).toBe('running');
      expect(contextFreshnessTone({ ...base, error: true, hasDigest: true })).toBe('danger');
      expect(contextFreshnessTone({ ...base, error: true })).toBe('danger');
      expect(contextFreshnessTone({ ...base, loading: true })).toBe('running');
      expect(contextFreshnessTone({ ...base, loading: true, hasDigest: true })).toBe('success');
      expect(contextFreshnessTone({ ...base, hasDigest: true })).toBe('success');
      expect(contextFreshnessTone(base)).toBe('neutral');
    });
  });

  describe('parseBugHashtags', () => {
    it('collects hashtags at the start of a line and skips markdown headings', () => {
      expect(parseBugHashtags('#frontend #ux\nsome detail')).toEqual(['frontend', 'ux']);
      // A "# " heading (space after hash) is not a tag.
      expect(parseBugHashtags('# Heading\nbody')).toEqual([]);
    });

    it('dedupes repeated tags and ignores mid-line hashes', () => {
      expect(parseBugHashtags('#bug\ntext with #notatag inline\n#bug')).toEqual(['bug']);
    });
  });

  describe('resolveAttachmentUrl', () => {
    it('routes a chat-attachments path through the per-project GET endpoint', () => {
      expect(resolveAttachmentUrl('demo', 'chat-attachments/shot.png')).toBe(
        '/api/v1/studio/runner/demo/orchestrator-chat/attachments/shot.png',
      );
    });

    it('returns the input unchanged when project or path is missing', () => {
      expect(resolveAttachmentUrl(null, 'chat-attachments/x.png')).toBe('chat-attachments/x.png');
      expect(resolveAttachmentUrl('demo', '')).toBe('');
    });
  });

  describe('suppressLocalDuplicates', () => {
    const turn = (id: string, text: string): OrchestratorChatTurn => ({
      id,
      ts: '2026-07-08T00:00:00Z',
      role: 'user',
      text,
    });

    it('hides the server user turn that a live local turn already represents', () => {
      const server = [turn('s1', 'hello')];
      const local = [turn('l1', 'hello')];
      expect(suppressLocalDuplicates(server, local).map((t) => t.id)).toEqual([]);
    });

    it('never pairs a refused local send with a later successful retry', () => {
      const refused = { ...turn('l1', 'hello'), pending: false, errorMessage: 'Quota refused' };
      const retry = turn('s2', 'hello');
      expect(suppressLocalDuplicates([retry], [refused])).toEqual([retry]);
    });

    it('keeps server turns that no local turn matches', () => {
      const server = [turn('s1', 'hello'), turn('s2', 'world')];
      const local = [turn('l1', 'hello')];
      expect(suppressLocalDuplicates(server, local).map((t) => t.id)).toEqual(['s2']);
    });
  });

  describe('sameOrchestratorChatTurns', () => {
    const turn: OrchestratorChatTurn = {
      id: 'turn-1',
      ts: '2026-07-23T12:00:00Z',
      role: 'orchestrator',
      text: 'AGT-2235 is ready',
      model: 'gpt-5',
      tokenUsage: {
        model: 'gpt-5',
        thinkingLevel: 'high',
        inputTokens: 10,
        outputTokens: 5,
        cacheReadTokens: 2,
        cacheCreationTokens: 1,
      },
      contextReceipt: {
        scope: 'task',
        contextKey: 'task:Agent Studio/AGT-2235',
        taskKey: 'AGT-2235',
        includedBlocks: ['task metadata', 'status.md'],
        capturedAt: '2026-07-23T11:59:58Z',
      },
      attachments: [{
        alt: 'evidence',
        relativePath: 'chat-attachments/evidence.png',
        mimeType: 'image/png',
      }],
    };

    it('treats a freshly deserialized but unchanged poll as equal', () => {
      const copy = JSON.parse(JSON.stringify([turn])) as OrchestratorChatTurn[];
      expect(sameOrchestratorChatTurns([turn], copy)).toBe(true);
    });

    it('propagates a settled owner decision on an existing reply', () => {
      const open = { id: 'DEC-AGT-1', mode: 'owner-only' as const, options: [{ id: 'reject', label: 'Reject' }] };
      expect(sameOrchestratorChatTurns(
        [{ ...turn, decisions: [open] }],
        [{ ...turn, decisions: [{ ...open, options: null, choice: 'reject' }] }],
      )).toBe(false);
    });

    it('refreshes a reply when its notes receipt arrives and retains equal snapshots', () => {
      const noted = { workspaceId: 'ws-one', instanceId: 'member-1', noteIds: ['N-17', 'N-20'] };
      const withReceipt = { ...turn, noted };
      expect(sameOrchestratorChatTurns([turn], [withReceipt])).toBe(false);
      expect(sameOrchestratorChatTurns([withReceipt], [{ ...turn, noted: { ...noted, noteIds: [...noted.noteIds] } }])).toBe(true);
    });

    it('propagates real turn and nested metadata changes', () => {
      expect(sameOrchestratorChatTurns([turn], [{ ...turn, text: 'changed' }])).toBe(false);
      expect(sameOrchestratorChatTurns([turn], [{
        ...turn,
        tokenUsage: { ...turn.tokenUsage!, outputTokens: 6 },
      }])).toBe(false);
      expect(sameOrchestratorChatTurns([turn], [{
        ...turn,
        attachments: [{ ...turn.attachments![0], relativePath: 'changed.png' }],
      }])).toBe(false);
      expect(sameOrchestratorChatTurns([turn], [{
        ...turn,
        contextReceipt: { ...turn.contextReceipt!, includedBlocks: ['task metadata'] },
      }])).toBe(false);
      expect(sameOrchestratorChatTurns([turn], [turn, { ...turn, id: 'turn-2' }])).toBe(false);
    });
  });

  describe('buildOrchestratorConversationEvents', () => {
    it('shows the configured and the executed model on a turn that ran another model (CH-10)', () => {
      const recorded: OrchestratorChatTurn = {
        id: 'fallback-reply',
        ts: '2026-12-19T10:00:00Z',
        role: 'orchestrator',
        text: 'Answered by the fallback.',
        model: 'claude-haiku-5-5',
        cliType: 'claude',
        configuredModel: 'gpt-6.2-sol',
        metadata: { model: 'claude-haiku-5-5', effort: 'low' },
      };
      const same: OrchestratorChatTurn = {
        ...recorded, id: 'same-reply', ts: '2026-12-19T10:01:00Z',
        model: 'gpt-6.2-sol', configuredModel: 'gpt-6.2-sol', metadata: { model: 'gpt-6.2-sol' },
      };

      const [fallback, plain] = buildOrchestratorConversationEvents([recorded, same], [], [], 'demo', 'project:demo');

      expect(fallback).toMatchObject({
        model: 'claude-haiku-5-5 (configured gpt-6.2-sol)',
        metadata: { model: 'claude-haiku-5-5 (configured gpt-6.2-sol)' },
      });
      expect(plain).toMatchObject({ model: 'gpt-6.2-sol', metadata: { model: 'gpt-6.2-sol' } });
    });

    it('puts the answering team member on its reply and leaves Studio chat replies without an author (TM-5)', () => {
      const member: OrchestratorChatTurn = {
        id: 'member', ts: '2026-12-20T10:00:00Z', role: 'orchestrator', text: 'Looks good.',
        memberInstanceId: 'quality-demo', memberHandle: '@quinn-demo', memberName: 'Quinn Berg', memberRole: 'Quality lead',
      };
      const studio: OrchestratorChatTurn = { id: 'studio', ts: '2026-12-20T10:01:00Z', role: 'orchestrator', text: 'Hi.' };
      const [memberEvent, studioEvent] = buildOrchestratorConversationEvents([member, studio], [], [], 'demo', 'project:demo');

      expect(memberEvent).toMatchObject({
        kind: 'message.orchestrator',
        author: { id: 'quality-demo', name: 'Quinn Berg', handle: 'quinn-demo', role: 'Quality lead', avatar: { initials: 'QB' } },
      });
      expect(studioEvent).not.toHaveProperty('author');
      expect(sameOrchestratorChatTurns([member], [{ ...member, memberName: 'Quinn' }])).toBe(false);
    });

    it('dedupes optimistic turns, resolves attachments, maps actors, and sorts the transcript', () => {
      const server: OrchestratorChatTurn[] = [
        {
          id: 'persisted-user',
          ts: '2026-07-08T00:01:00Z',
          role: 'user',
          text: 'hello',
          attachments: [{ alt: 'local shot', relativePath: 'chat-attachments/local.png' }],
        },
        {
          id: 'reply',
          ts: '2026-07-08T00:02:00Z',
          role: 'orchestrator',
          text: 'partial answer',
          model: 'claude-opus-4-8',
          tokenUsage: {
            model: 'claude-opus-4-8',
            thinkingLevel: 'high',
            inputTokens: 20,
            outputTokens: 10,
            cacheReadTokens: 0,
            cacheCreationTokens: 0,
          },
          errorMessage: 'connection closed',
          attachments: [{ alt: 'reply shot', relativePath: 'chat-attachments/reply image.png' }],
        },
      ];
      const local = [{
        id: 'local-user',
        ts: '2026-07-08T00:01:00Z',
        role: 'user' as const,
        text: 'hello',
        pending: true,
        localAttachments: [{ alt: 'local shot', previewUrl: 'blob:local-shot' }],
      }];
      const inline: ChatEvent[] = [{
        id: 'memory',
        kind: 'memory-refreshed',
        timestamp: '2026-07-08T00:00:00Z',
        summary: 'Context rebuilt',
      }];

      const events = buildOrchestratorConversationEvents(
        server,
        local,
        inline,
        'Agent Studio',
        'project:Agent Studio',
      );

      expect(events.map(event => event.id)).toEqual([
        'memory',
        'local-user',
        'local-user:attachment:0',
        'reply',
        'reply:attachment:0',
      ]);
      expect(events[0]).toMatchObject({
        kind: 'system.status',
        category: 'memory-refreshed',
        label: 'Memory refreshed',
      });
      expect(events[1]).toMatchObject({
        kind: 'message.user',
        actor: 'You',
        body: 'hello',
      });
      expect(events[2]).toMatchObject({
        kind: 'artifact.image',
        caption: 'local shot',
        url: 'blob:local-shot',
      });
      expect(events[3]).toMatchObject({
        kind: 'message.orchestrator',
        actor: 'Orchestrator',
        severity: 'error',
        model: 'claude-opus-4-8',
        thinkingLevel: 'high',
      });
      expect((events[3] as { body: string }).body).toContain('**Error:** connection closed');
      expect(events[4]).toMatchObject({
        kind: 'artifact.image',
        caption: 'reply shot',
        url: '/api/v1/studio/runner/Agent%20Studio/orchestrator-chat/attachments/reply%20image.png',
      });
      expect(events.every(event => event.rawRange.source === 'project:Agent Studio')).toBe(true);
    });

    it('maps each legacy inline card to the closest semantic conversation event', () => {
      const inline: ChatEvent[] = [
        {
          id: 'tool', kind: 'tool-call', timestamp: '2026-07-08T00:00:00Z',
          summary: 'Read src/app.ts',
        },
        {
          id: 'watchdog', kind: 'watchdog', timestamp: '2026-07-08T00:01:00Z',
          summary: 'Tool phase silent for 90s', severity: 'warn', detail: 'Waiting for output',
        },
        {
          id: 'rate', kind: 'rate-limit', timestamp: '2026-07-08T00:02:00Z',
          summary: '5h window at 78%',
        },
        {
          id: 'decision', kind: 'decision', timestamp: '2026-07-08T00:03:00Z',
          summary: 'Reissue once', detail: 'Open items remain', decisionType: 'reissue',
        },
        {
          id: 'update', kind: 'update', timestamp: '2026-07-08T00:04:00Z',
          summary: 'Index updated',
        },
        {
          id: 'task', kind: 'task', timestamp: '2026-07-08T00:05:00Z',
          summary: 'Created AGT-1', actionLabel: 'Open task',
        },
        {
          id: 'recovered', kind: 'session-recovered', timestamp: '2026-07-08T00:06:00Z',
          summary: 'Retry succeeded',
        },
      ];

      const events = buildOrchestratorConversationEvents([], [], inline, 'demo', 'project:demo');

      expect(events.map(event => event.kind)).toEqual([
        'toolBurst',
        'supervisor.wait',
        'system.status',
        'decision.orchestrator',
        'system.status',
        'system.status',
        'supervisor.wait',
      ]);
      expect(events[0]).toMatchObject({
        count: 1,
        families: { other: 1 },
        samples: { other: 'Read src/app.ts' },
      });
      expect(events[1]).toMatchObject({ state: 'quiet', quietSeconds: 90 });
      expect(events[3]).toMatchObject({
        decisionType: 'reissue',
        reason: 'Reissue once',
        evidence: 'Open items remain',
      });
      expect(events[5]).toMatchObject({ category: 'task', nextStep: 'Open task' });
      expect(events[6]).toMatchObject({ state: 'resumed', quietSeconds: 0 });
    });
  });

  describe('buildDemoEvents', () => {
    it('seeds one card per demo event kind, anchored on baseTs', () => {
      const base = Date.parse('2026-07-08T00:00:00Z');
      const events = buildDemoEvents(base);
      // Six event kinds plus the four decision sub-types = nine cards.
      expect(events).toHaveLength(9);
      expect(events.map((e) => e.kind)).toEqual([
        'tool-call',
        'watchdog',
        'rate-limit',
        'session-recovered',
        'memory-refreshed',
        'decision',
        'decision',
        'decision',
        'decision',
      ]);
      // First card sits exactly on baseTs; later cards are offset forward
      // so the demo timeline renders in a stable chronological order.
      expect(events[0].timestamp).toBe(new Date(base).toISOString());
      const ordered = events.map((e) => Date.parse(e.timestamp));
      expect(ordered).toEqual([...ordered].sort((a, b) => a - b));
    });
  });

  describe('streamed turns (CH-3)', () => {
    const user: OrchestratorChatTurn = { id: 'u1', ts: '2026-12-14T08:00:00Z', role: 'user', text: 'Which cards are escalated?' };
    const reply: OrchestratorChatTurn = { id: 'reply-1', ts: '2026-12-14T08:00:09Z', role: 'orchestrator', text: 'Five cards.' };
    const live = (overrides: Partial<LiveChatTurn> = {}): LiveChatTurn => ({
      contextKey: 'project:demo', turnId: 'turn-1', status: 'running', lastSeq: 3,
      // A browser clock ahead of the server must not move the rows above the question.
      acceptedAt: '2026-12-14T09:00:00Z',
      steps: [
        { stepId: 'item_1', label: 'Read board digest', kind: 'read', status: 'done',
          startedAt: '2026-12-14T07:59:00Z', finishedAt: '2026-12-14T07:59:00.400Z', seq: 1 },
        { stepId: 'item_2', label: 'rg escalation', kind: 'search', status: 'running',
          startedAt: '2026-12-14T07:59:01Z', finishedAt: null, seq: 2 },
      ],
      messages: ['Five cards moved'], draft: '', textAt: '2026-12-14T07:59:02Z',
      replyTurnId: null, error: null, endedAt: null, stopRequested: false,
      ...overrides,
    });
    const build = (serverTurns: OrchestratorChatTurn[], turns: LiveChatTurn[]) =>
      buildOrchestratorConversationEvents(serverTurns, [], [], 'demo', 'project:demo', true, turns);

    it('shows the running turn\'s steps and streamed text after the question', () => {
      const events = build([user], [live()]);

      expect(events.map(event => event.id)).toEqual(['u1', 'live:turn-1:step:item_1', 'live:turn-1:step:item_2', 'live:turn-1:reply']);
      const step = events[1];
      expect(step).toEqual(expect.objectContaining({
        kind: 'toolBurst', status: 'done', families: { read: 1 }, samples: { read: 'Read board digest' }, durationMs: 400,
      }));
      expect(events[2]).toEqual(expect.objectContaining({ status: 'running', families: { search: 1 } }));
      expect(events[3]).toEqual(expect.objectContaining({ kind: 'message.orchestrator', body: 'Five cards moved', pending: true }));
    });

    it('puts the steps before the stored reply and the Stopped marker after it', () => {
      const stopped = live({ status: 'stopped', replyTurnId: 'reply-1', endedAt: '2026-12-14T08:00:09Z' });
      const events = build([user, reply], [stopped]);

      expect(events.map(event => event.id)).toEqual([
        'u1', 'live:turn-1:step:item_1', 'live:turn-1:step:item_2', 'reply-1', 'live:turn-1:stopped',
      ]);
      expect(events.at(-1)).toEqual(expect.objectContaining({ kind: 'system.status', label: 'Stopped' }));
    });

    it('preserves steering identity and placement as the stored reply arrives before the terminal event', () => {
      const steering = { id: 'follow-up-1', at: '2026-12-14T08:00:04Z', text: 'Focus on the migration.' };
      const running = live({ steeringMessages: [steering] });
      const stored = { ...reply, steeringMessages: [steering] };
      const expected = ['u1', 'live:turn-1:step:item_1', 'live:turn-1:step:item_2', 'steering:follow-up-1'];
      expect(build([user], [running]).map(event => event.id)).toEqual([...expected, 'live:turn-1:reply']);
      expect(build([user, stored], [running]).map(event => event.id)).toEqual([...expected, 'reply-1']);
      expect(build([user, stored], [live({ status: 'completed', replyTurnId: reply.id, steeringMessages: [steering] })])
        .map(event => event.id)).toEqual([...expected, 'reply-1']);
      expect(build([user, stored], []).map(event => event.id)).toEqual(['u1', 'steering:follow-up-1', 'reply-1']);
    });

    it('links the question to its stored reply or keeps it with the failure when there is no reply', () => {
      const local = [{ ...user, id: 'local:1', streamId: 'turn-1', pending: true }];

      expect(settleLocalTurns(live({ status: 'completed', replyTurnId: 'reply-1' }), local)).toEqual([
        expect.objectContaining({ id: 'local:1', pending: false, storedReplyId: 'reply-1' }),
      ]);
      expect(settleLocalTurns(live({ status: 'failed', error: 'Quota refused' }), local)).toEqual([
        expect.objectContaining({ id: 'local:1', pending: false, errorMessage: 'Quota refused' }),
      ]);
    });

    it('keeps the streamed text until the stored reply has been read back', () => {
      const finished = live({ status: 'completed', replyTurnId: 'reply-1' });

      expect(build([user], [finished]).map(event => event.id)).toContain('live:turn-1:reply');
      expect(build([user, reply], [finished]).map(event => event.id)).not.toContain('live:turn-1:reply');
    });
  });
});
