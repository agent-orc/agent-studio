import { teamHref } from '../../../../core/navigation/studio-route';
import type { OrchestratorChatTurn } from '../../../../features/orchestrator';
import type { ChatEvent, ConversationEvent, RawLineRange, ToolFamily } from 'coding-agent-chat/core';
import type { LiveChatTurn, LiveChatTurnStep } from '../../state/orchestrator-chat-turn-stream.store';
import { adaptChatTurnMetadata, chatMetadataLibraryEnabled, chatTurnModelLabel } from '../../chat-turn-metadata.adapter';
import { handoverDividerEvent, handoverOfferEvent } from '../../chat-handover';
import { questionOptionsEvent } from '../../chat-question';
import { turnAuthor } from '../../chat-recipient';
import { opinionGroupEvent, placedOpinionGroups, showsInOpinionGroup } from '../../chat-opinion';
import type { ChatOpinionGroup } from '../../models/orchestrator.model';
import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';

/**
 * Pure helpers for the orchestrator side sheet. Extracted from the
 * component controller so the component .ts stays within its size budget
 * while the navigation-context / pin logic (MC-2) lives inline where it
 * belongs. These functions carry no Angular dependency and are unit-tested
 * directly.
 */

/**
 * Hide any server user turn that an in-flight local turn already represents.
 *
 * After the operator hits Send we render a local "optimistic" turn so the
 * bubble shows up immediately (including the inline blob preview of any
 * attached image). When the round-trip to the orchestrator finishes the
 * server now reports the same user turn back, but the local turn is still
 * on screen until the persisted attachment URL has been pre-decoded into
 * the browser image cache. Without this dedup, the user would see the
 * bubble briefly duplicate during that pre-decode window.
 *
 * Only match rows appended after the send. Pair each local turn, newest first,
 * with the newest unmatched server user turn that has the same text and
 * the same number of attachments. Pairing is greedy and one-shot so
 * sending the same message twice in a row only suppresses one copy per
 * local turn.
 */
export function suppressLocalDuplicates(
  server: readonly OrchestratorChatTurn[],
  local: readonly OptimisticOrchestratorChatTurn[]
): OrchestratorChatTurn[] {
  if (local.length === 0) return [...server];
  const localUsers = local.filter(t => t.role === 'user' && (!t.errorMessage || t.streamId));
  if (localUsers.length === 0) return [...server];
  const suppress = new Set<string>();
  for (const lt of localUsers.reverse()) {
    const ltAttCount = lt.localAttachments?.length ?? lt.attachments?.length ?? 0;
    for (let i = server.length - 1; i >= 0; i--) {
      const st = server[i];
      if (st.id === lt.afterTurnId) break;
      if (suppress.has(st.id)) continue;
      if (st.role !== 'user') continue;
      if ((st.text ?? '') !== (lt.text ?? '')) continue;
      const stAttCount = st.attachments?.length ?? 0;
      if (stAttCount !== ltAttCount) continue;
      suppress.add(st.id);
      break;
    }
  }
  return suppress.size === 0 ? [...server] : server.filter((s) => !suppress.has(s.id));
}

export type OptimisticOrchestratorChatTurn = OrchestratorChatTurn & {
  pending?: boolean;
  afterTurnId?: string;
  streamId?: string;
  storedReplyId?: string;
  localAttachments?: { alt: string; previewUrl: string }[];
};

/**
 * Signal equality for the polled server transcript.
 *
 * The endpoint deserializes a fresh object graph on every heartbeat even when
 * no turn changed. Treating that graph as new makes the conversation projection
 * and every Markdown host run again; Studio's task-reference hydrator then has
 * to replace the same AGT-* text with the same microcards, which is visible as
 * selective pill flicker. Compare the complete persisted turn contract so a
 * real text, metadata, token, error, attachment or decision change still propagates.
 */
export function sameOrchestratorChatTurns(
  previous: readonly OrchestratorChatTurn[],
  current: readonly OrchestratorChatTurn[],
): boolean {
  if (previous === current) return true;
  if (previous.length !== current.length) return false;
  return previous.every((left, index) => {
    const right = current[index];
    return left.id === right.id
      && left.ts === right.ts
      && left.role === right.role
      && left.text === right.text
      && (left.model ?? null) === (right.model ?? null)
      && (left.errorMessage ?? null) === (right.errorMessage ?? null)
      && sameContextReceipt(left.contextReceipt, right.contextReceipt)
      && sameTokenUsage(left.tokenUsage, right.tokenUsage)
      && JSON.stringify(left.metadata ?? null) === JSON.stringify(right.metadata ?? null)
      && sameAttachments(left.attachments, right.attachments)
      && JSON.stringify(left.proposals ?? null) === JSON.stringify(right.proposals ?? null)
      && JSON.stringify(left.decisions ?? null) === JSON.stringify(right.decisions ?? null)
      && JSON.stringify(left.noted ?? null) === JSON.stringify(right.noted ?? null)
      && JSON.stringify(left.question ?? null) === JSON.stringify(right.question ?? null)
      && JSON.stringify(left.answer ?? null) === JSON.stringify(right.answer ?? null)
      && JSON.stringify(left.verdict ?? null) === JSON.stringify(right.verdict ?? null)
      && JSON.stringify(left.opinion ?? null) === JSON.stringify(right.opinion ?? null)
      && JSON.stringify(left.handover ?? null) === JSON.stringify(right.handover ?? null)
      && (['memberInstanceId', 'memberHandle', 'memberName', 'memberRole'] as const)
        .every(field => (left[field] ?? null) === (right[field] ?? null));
  });
}

function sameContextReceipt(
  left: OrchestratorChatTurn['contextReceipt'],
  right: OrchestratorChatTurn['contextReceipt'],
): boolean {
  if (left === right) return true;
  if (!left || !right) return left == null && right == null;
  return left.scope === right.scope
    && left.contextKey === right.contextKey
    && (left.taskKey ?? null) === (right.taskKey ?? null)
    && left.capturedAt === right.capturedAt
    && left.includedBlocks.length === right.includedBlocks.length
    && left.includedBlocks.every((block, index) => block === right.includedBlocks[index]);
}

function sameTokenUsage(
  left: OrchestratorChatTurn['tokenUsage'],
  right: OrchestratorChatTurn['tokenUsage'],
): boolean {
  if (left === right) return true;
  if (!left || !right) return left == null && right == null;
  return (left.model ?? null) === (right.model ?? null)
    && (left.thinkingLevel ?? null) === (right.thinkingLevel ?? null)
    && left.inputTokens === right.inputTokens
    && left.outputTokens === right.outputTokens
    && left.cacheReadTokens === right.cacheReadTokens
    && left.cacheCreationTokens === right.cacheCreationTokens;
}

function sameAttachments(
  left: OrchestratorChatTurn['attachments'],
  right: OrchestratorChatTurn['attachments'],
): boolean {
  if (left === right) return true;
  if (!left || !right) return left == null && right == null;
  if (left.length !== right.length) return false;
  return left.every((attachment, index) => {
    const candidate = right[index];
    return attachment.alt === candidate.alt
      && attachment.relativePath === candidate.relativePath
      && (attachment.inlineBase64 ?? null) === (candidate.inlineBase64 ?? null)
      && (attachment.mimeType ?? null) === (candidate.mimeType ?? null);
  });
}

/**
 * Project the side sheet's transport-specific transcript into the canonical
 * `coding-agent-chat` conversation grammar.
 *
 * The orchestrator endpoint returns simple user/orchestrator turns while the
 * optimistic path temporarily holds a second, local representation of the
 * newest user turn. The next-gen conversation view must receive one ordered
 * event stream, so this adapter suppresses that overlap, resolves both local
 * and persisted attachment URLs, and translates the legacy inline event-card
 * contract into the closest semantic `ConversationEvent` kind.
 *
 * A reply's structured question (CH-9) follows it as a `question.options`
 * block. Streamed turns (CH-3) add their step rows, the answer text while it
 * streams, and a Stopped marker; see {@link placeLiveTurns}.
 *
 * A second opinion (AGT-5103) shows as one `opinion.group`: on a chat answer it
 * takes the place of the first answer's message, on a proposal it follows it.
 */
export function buildOrchestratorConversationEvents(
  serverTurns: readonly OrchestratorChatTurn[],
  localTurns: readonly OptimisticOrchestratorChatTurn[],
  inlineEvents: readonly ChatEvent[],
  projectName: string | null,
  source: string,
  metadataEnabled = true,
  liveTurns: readonly LiveChatTurn[] = [],
  opinionGroups: readonly ChatOpinionGroup[] = [],
  teamEditor = '',
): ConversationEvent[] {
  const persisted = suppressLocalDuplicates(serverTurns, localTurns);
  const turns: readonly OptimisticOrchestratorChatTurn[] = [...persisted, ...localTurns];
  const projected: { event: ConversationEvent; inputIndex: number; sortAt?: string }[] = [];
  const steeringReplies = new Map<string, string>();
  const groups = placedOpinionGroups(turns, opinionGroups);

  turns.forEach((turn, index) => {
    if (showsInOpinionGroup(turn, groups)) return;
    const localAttachments = turn.localAttachments?.map(attachment => ({
      alt: attachment.alt,
      url: attachment.previewUrl,
    })) ?? [];
    const persistedAttachments = (turn.attachments ?? []).map(attachment => ({
      alt: attachment.alt,
      url: resolveAttachmentUrl(projectName, attachment.relativePath),
    }));
    const attachments = localAttachments.length > 0 ? localAttachments : persistedAttachments;
    const error = turn.errorMessage?.trim();
    const text = error
      ? `${turn.text ? `${turn.text}\n\n` : ''}**Error:** ${error}`
      : turn.text;
    const noted = turn.noted;
    const answer = turn.opinion?.role === 'notice' && teamEditor ? `${text}\n\n[Open team editor](${teamEditor})` : text;
    const body = noted?.noteIds.length ? [
      answer,
      `**Noted** · [Open notes](${teamHref({
        kind: 'team', teamMemberId: noted.instanceId, workspaceId: noted.workspaceId, memberSection: 'notes',
      })})`,
      noted.noteIds.map(id => `- \`${id}\``).join('\n'),
    ].filter(Boolean).join('\n\n') : answer;
    const author = turnAuthor(turn);
    const libraryMetadata = metadataEnabled && chatMetadataLibraryEnabled()
      ? adaptChatTurnMetadata(turn.metadata, turn.configuredModel) : null;

    const asked = groups.filter(group => group.answerTurnId === turn.id);
    const replacing = asked.find(group => group.kind === 'answer');
    asked.filter(group => group !== replacing).forEach((group, groupIndex) => projected.push({
      inputIndex: index + 0.9991 + groupIndex / 10_000,
      event: opinionGroupEvent(group, turn, body, rangeFor(source, index)),
    }));
    projected.push({
      inputIndex: index,
      event: replacing ? opinionGroupEvent(replacing, turn, body, rangeFor(source, index)) : {
        id: turn.id,
        kind: turn.role === 'user' ? 'message.user' : 'message.orchestrator',
        timestamp: turn.ts,
        severity: error ? 'error' : undefined,
        model: chatTurnModelLabel(turn.model ?? turn.tokenUsage?.model, turn.configuredModel),
        thinkingLevel: turn.tokenUsage?.thinkingLevel ?? null,
        rawRange: rangeFor(source, index),
        body,
        actor: turn.role === 'user' ? 'You' : 'Orchestrator',
        // TM-5: a member reply shows the member's monogram, name and role in its header.
        ...(author ? { author } : {}),
        ...(libraryMetadata ? {
          metadata: libraryMetadata.metadata,
          metadataCapabilities: libraryMetadata.capabilities,
        } : {}),
      },
    });

    for (const message of turn.steeringMessages ?? []) {
      steeringReplies.set(message.id, turn.id);
      projected.push({
        inputIndex: index - 0.001,
        sortAt: turn.ts,
        event: steeringEvent(message, source, index),
      });
    }

    attachments.forEach((attachment, attachmentIndex) => {
      projected.push({
        inputIndex: index + (attachmentIndex + 1) / (attachments.length + 1),
        event: {
          id: `${turn.id}:attachment:${attachmentIndex}`,
          kind: 'artifact.image',
          timestamp: turn.ts,
          rawRange: rangeFor(source, index),
          caption: attachment.alt,
          url: attachment.url,
          sourcePath: attachment.url,
          durablePath: null,
          sourceTool: 'orchestrator-chat',
        },
      });
    });

    // CH-9: a structured question renders as option buttons below its reply.
    const question = questionOptionsEvent(turn, turns.slice(index + 1), rangeFor(source, index));
    if (question) projected.push({ inputIndex: index + 0.999, event: question });
    // AGT-5102: a member's handover offer follows its reply; the confirming user turn is followed by the divider.
    // A second opinion runs beside the conversation, so it leaves the offer open, as on the server.
    const offer = handoverOfferEvent(turn, turns.slice(index + 1).filter(later => !later.opinion), rangeFor(source, index));
    if (offer) projected.push({ inputIndex: index + 0.9995, event: offer });
    const divider = handoverDividerEvent(turn, rangeFor(source, index));
    if (divider) projected.push({ inputIndex: index + 0.9999, event: divider });
  });

  inlineEvents.forEach((event, index) => {
    const inputIndex = turns.length + index;
    projected.push({
      inputIndex,
      event: projectInlineEvent(event, rangeFor(source, inputIndex)),
    });
  });

  // A turn that ended without a stored reply has no anchor; its rows sort by time.
  liveTurns
    .filter(turn => turn.status !== 'running' && !turn.replyTurnId
      && !turn.steeringMessages?.some(message => steeringReplies.has(message.id)))
    .flatMap(turn => liveTurnEvents(turn, source))
    .forEach((event, index) => projected.push({ inputIndex: turns.length + inlineEvents.length + index, event }));

  const ordered = projected
    .sort((left, right) => compareTimestamp(left.sortAt ?? left.event.timestamp, right.sortAt ?? right.event.timestamp)
      || left.inputIndex - right.inputIndex)
    .map(item => item.event);
  return placeLiveTurns(ordered, liveTurns, source, steeringReplies);
}

/**
 * Only settle the question accepted for this stream. Keep it until a history
 * read contains the stored reply, even across a disconnect or a thread switch.
 */
export function settleLocalTurns(
  turn: LiveChatTurn,
  localTurns: readonly OptimisticOrchestratorChatTurn[],
): OptimisticOrchestratorChatTurn[] {
  return localTurns.flatMap(local => {
    if (local.streamId !== turn.turnId) return [local];
    if (turn.replyTurnId) return [{ ...local, pending: false, storedReplyId: turn.replyTurnId }];
    if (turn.status !== 'failed') return [];
    return [{ ...local, pending: false, errorMessage: turn.error?.trim() || 'The chat turn failed.' }];
  });
}

/**
 * Place the rows of streamed turns by structure rather than by clock, so a
 * browser clock that differs from the server's cannot move a step above the
 * question. Once the stored reply is in the transcript, the turn's steps go
 * right before it and its Stopped marker right after it, and the streamed
 * text gives way to the stored reply. Until then (the turn is running, or the
 * history has not been read again yet) the rows follow the newest message.
 */
function placeLiveTurns(
  ordered: readonly ConversationEvent[],
  liveTurns: readonly LiveChatTurn[],
  source: string,
  steeringReplies: ReadonlyMap<string, string>,
): ConversationEvent[] {
  let events = [...ordered];
  const tail: ConversationEvent[] = [];
  for (const turn of liveTurns) {
    const replyId = turn.replyTurnId ?? turn.steeringMessages
      ?.map(message => steeringReplies.get(message.id)).find(id => id !== undefined);
    if (turn.status !== 'running' && !replyId) continue;
    const replyIndex = replyId ? events.findIndex(event => event.id === replyId) : -1;
    if (replyIndex < 0) {
      tail.push(...liveTurnEvents(turn, source));
      continue;
    }
    // Persisted steering rows are anchored directly before their reply.
    // Keep the same IDs and position the live steps before the steering rows.
    let before = replyIndex;
    while (before > 0 && events[before - 1].id.startsWith('steering:') &&
      steeringReplies.get(events[before - 1].id.slice('steering:'.length)) === replyId) before--;
    let after = replyIndex + 1;
    while (after < events.length && events[after].id.startsWith(`${replyId}:attachment:`)) after++;
    events = [
      ...events.slice(0, before),
      ...turn.steps.map(step => liveStepEvent(turn, step, source)),
      ...events.slice(before, after),
      ...(turn.status === 'stopped' ? [stoppedMarker(turn, source)] : []),
      ...events.slice(after),
    ];
  }
  return [...events, ...tail];
}

function liveTurnEvents(turn: LiveChatTurn, source: string): ConversationEvent[] {
  const text = liveTurnText(turn);
  return [
    ...turn.steps.map(step => liveStepEvent(turn, step, source)),
    ...(turn.steeringMessages ?? []).map(message => steeringEvent(message, source)),
    ...(text ? [{
      id: `live:${turn.turnId}:reply`,
      kind: 'message.orchestrator' as const,
      timestamp: turn.textAt ?? turn.acceptedAt,
      rawRange: { source, start: turn.lastSeq, end: turn.lastSeq },
      body: text,
      actor: 'Orchestrator',
      pending: turn.status === 'running',
    }] : []),
    ...(turn.status === 'stopped' ? [stoppedMarker(turn, source)] : []),
  ];
}

function steeringEvent(message: { id: string; at: string; text: string }, source: string, index = 0): ConversationEvent {
  return {
    id: `steering:${message.id}`,
    kind: 'message.user',
    timestamp: message.at,
    rawRange: rangeFor(source, index),
    body: `**Steering message**\n\n${message.text}`,
    actor: 'You',
  };
}

function liveStepEvent(turn: LiveChatTurn, step: LiveChatTurnStep, source: string): ConversationEvent {
  const family = stepFamily(step.kind);
  const durationMs = step.finishedAt ? Date.parse(step.finishedAt) - Date.parse(step.startedAt) : 0;
  return {
    id: `live:${turn.turnId}:step:${step.stepId}`,
    kind: 'toolBurst',
    timestamp: step.startedAt,
    rawRange: { source, start: step.seq, end: step.seq },
    status: step.status,
    count: 1,
    families: { [family]: 1 },
    failures: step.status === 'failed' ? 1 : 0,
    durationMs: Number.isFinite(durationMs) && durationMs > 0 ? durationMs : 0,
    samples: { [family]: step.label },
    collapsedByDefault: true,
  };
}

function stoppedMarker(turn: LiveChatTurn, source: string): ConversationEvent {
  return {
    id: `live:${turn.turnId}:stopped`,
    kind: 'system.status',
    timestamp: turn.endedAt ?? turn.acceptedAt,
    rawRange: { source, start: turn.lastSeq, end: turn.lastSeq },
    category: 'turn-stopped',
    label: 'Stopped',
    explanation: liveTurnText(turn)
      ? 'You stopped this turn. The answer above is what the model wrote before the stop.'
      : 'You stopped this turn before the model answered.',
  };
}

/** The answer text seen so far, joined the way the backend joins a partial answer. */
function liveTurnText(turn: LiveChatTurn): string {
  return [...turn.messages, turn.draft].filter(text => text.length > 0).join('\n');
}

/** CH-1 step kinds (`CodexItemKinds`) to the library's tool families. */
function stepFamily(kind: string): ToolFamily {
  switch (kind) {
    case 'command': return 'command';
    case 'read': return 'read';
    case 'search':
    case 'web_search': return 'search';
    case 'file_change': return 'edit';
    case 'plan': return 'todo';
    default: return 'other';
  }
}

function projectInlineEvent(event: ChatEvent, rawRange: RawLineRange): ConversationEvent {
  const base = {
    id: event.id,
    timestamp: event.timestamp,
    severity: event.severity,
    rawRange,
  } as const;

  switch (event.kind) {
    case 'tool-call':
      return {
        ...base,
        kind: 'toolBurst',
        count: 1,
        families: { other: 1 },
        failures: event.severity === 'error' ? 1 : 0,
        durationMs: 0,
        samples: { other: event.summary },
        collapsedByDefault: true,
      };
    case 'watchdog':
      return {
        ...base,
        kind: 'supervisor.wait',
        state: event.severity === 'error' || /\bkill(?:ed)?\b/i.test(event.summary) ? 'killed' : 'quiet',
        quietSeconds: secondsFrom(event.summary),
        reason: event.detail ? `${event.summary}\n\n${event.detail}` : event.summary,
      };
    case 'session-recovered':
      return {
        ...base,
        kind: 'supervisor.wait',
        state: 'resumed',
        quietSeconds: 0,
        reason: event.detail ? `${event.summary}\n\n${event.detail}` : event.summary,
      };
    case 'decision':
      return {
        ...base,
        kind: 'decision.orchestrator',
        decisionType: event.decisionType ?? 'decision',
        reason: event.summary,
        evidence: event.detail,
        action: event.actionLabel,
      };
    case 'rate-limit':
    case 'update':
    case 'task':
    case 'memory-refreshed':
      return {
        ...base,
        kind: 'system.status',
        category: event.kind,
        label: inlineEventLabel(event.kind),
        explanation: event.detail ? `${event.summary}\n\n${event.detail}` : event.summary,
        nextStep: event.actionLabel,
      };
  }
}

function rangeFor(source: string, index: number): RawLineRange {
  const line = index + 1;
  return { source, start: line, end: line };
}

function compareTimestamp(left: string, right: string): number {
  const leftMs = Date.parse(left);
  const rightMs = Date.parse(right);
  if (!Number.isFinite(leftMs) || !Number.isFinite(rightMs)) return 0;
  return leftMs - rightMs;
}

function secondsFrom(summary: string): number {
  const match = /\b(\d+)\s*s(?:ec(?:ond)?s?)?\b/i.exec(summary);
  return match ? Number(match[1]) : 0;
}

function inlineEventLabel(kind: Extract<ChatEvent['kind'], 'rate-limit' | 'update' | 'task' | 'memory-refreshed'>): string {
  switch (kind) {
    case 'rate-limit': return 'Rate limit';
    case 'update': return 'Update';
    case 'task': return 'Task';
    case 'memory-refreshed': return 'Memory refreshed';
  }
}

/**
 * Resolve a persisted chat attachment's relative path to the GET endpoint
 * that actually serves the bytes. Server returns `chat-attachments/<file>`;
 * we strip that prefix and route through the per-project attachments route
 * so the `<img>` in the bubble loads. Returns the input unchanged when the
 * project or path is missing.
 */
export function resolveAttachmentUrl(projectName: string | null, relativePath: string): string {
  if (!projectName || !relativePath) return relativePath;
  const fileName = relativePath.startsWith('chat-attachments/')
    ? relativePath.substring('chat-attachments/'.length)
    : relativePath;
  return `/api/v1/studio/runner/${encodeURIComponent(projectName)}/orchestrator-chat/attachments/${encodeURIComponent(fileName)}`;
}

/** Inputs of the context freshness line in the side-sheet scope row. */
export interface ContextFreshnessInput {
  refreshing: boolean;
  error: boolean;
  loading: boolean;
  hasDigest: boolean;
}

/**
 * Context freshness to indicator tone, in the same precedence as the
 * digest service's `statusText()`: refreshing or first load is running, a
 * failed refresh or unavailable context is danger, a captured digest is
 * success and "Context not loaded" stays neutral.
 */
export function contextFreshnessTone(state: ContextFreshnessInput): StatusTone {
  if (state.refreshing) return 'running';
  if (state.error) return 'danger';
  if (state.loading && !state.hasDigest) return 'running';
  return state.hasDigest ? 'success' : 'neutral';
}
