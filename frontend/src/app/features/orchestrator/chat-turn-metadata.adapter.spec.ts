import { describe, expect, it } from 'vitest';
import { adaptChatTurnMetadata, chatMetadataLibraryEnabled, chatTurnModelLabel } from './chat-turn-metadata.adapter';

describe('chat turn metadata adapter', () => {
  it('enables the library binding with the published 0.5.0 pin', () => {
    expect(chatMetadataLibraryEnabled('0.4.1')).toBe(false);
    expect(chatMetadataLibraryEnabled('0.5.0')).toBe(true);
    expect(chatMetadataLibraryEnabled('1.0.0')).toBe(true);
  });

  it('is open for the pinned coding-agent-chat dependency', () => {
    expect(chatMetadataLibraryEnabled()).toBe(true);
  });

  it('names the configured model beside the executed one only when they differ', () => {
    expect(chatTurnModelLabel('claude-haiku-5-5', 'gpt-6.2-sol')).toBe('claude-haiku-5-5 (configured gpt-6.2-sol)');
    expect(chatTurnModelLabel('gpt-6.2-sol', 'gpt-6.2-sol')).toBe('gpt-6.2-sol');
    expect(chatTurnModelLabel('gpt-6.2-sol', null)).toBe('gpt-6.2-sol');
    expect(chatTurnModelLabel(null, null)).toBeNull();
    expect(adaptChatTurnMetadata({ model: 'claude-haiku-5-5' }, 'gpt-6.2-sol')?.metadata.model)
      .toBe('claude-haiku-5-5 (configured gpt-6.2-sol)');
  });

  it('maps usage, price, provider identity and queue plus run durations', () => {
    expect(adaptChatTurnMetadata({
      model: 'gpt-6-astra', effort: 'medium', providerThreadId: 'thread-1', host: 'runner-01',
      queuedAt: '2026-09-26T09:00:00Z', startedAt: '2026-09-26T09:00:03Z',
      finishedAt: '2026-09-26T09:00:07Z', inputTokens: 10, cachedInputTokens: 20,
      outputTokens: 5, reasoningTokens: 2, cost: 0.0001, currency: 'USD',
      priceCatalogueVersion: 'TokenEconomy/0.3.5',
    })).toEqual({
      metadata: {
        model: 'gpt-6-astra', effort: 'medium', providerThreadId: 'thread-1', host: 'runner-01',
        inputTokens: 10, cachedInputTokens: 20, outputTokens: 5, reasoningTokens: 2,
        cost: 0.0001, currency: 'USD', priceCatalogueVersion: 'TokenEconomy/0.3.5',
        queueDurationMs: 3000, runDurationMs: 4000,
      },
      capabilities: {
        tokens: true, cost: true, reasoningTokens: true, queueDuration: true,
        runDuration: true, providerThreadId: true, firstOutput: false,
      },
    });
  });

  it('maps the first output and first text times from the start of the run (CAC-37)', () => {
    const adapted = adaptChatTurnMetadata({
      startedAt: '2026-12-19T09:00:00Z', firstEventAt: '2026-12-19T09:00:00.400Z',
      firstTextAt: '2026-12-19T09:00:01.600Z', finishedAt: '2026-12-19T09:00:05Z',
    });
    expect(adapted?.metadata).toMatchObject({ firstOutputMs: 400, firstTextMs: 1600 });
    expect(adapted?.capabilities.firstOutput).toBe(true);
  });

  it('leaves the first output times unknown without a start or with a time before it', () => {
    const withoutStart = adaptChatTurnMetadata({ firstEventAt: '2026-12-19T09:00:00Z', firstTextAt: '2026-12-19T09:00:01Z' });
    expect(withoutStart?.metadata.firstOutputMs).toBeUndefined();
    expect(withoutStart?.metadata.firstTextMs).toBeUndefined();
    expect(withoutStart?.capabilities.firstOutput).toBe(false);
    const early = adaptChatTurnMetadata({ startedAt: '2026-12-19T09:00:02Z', firstTextAt: '2026-12-19T09:00:01Z' });
    expect(early?.metadata.firstTextMs).toBeUndefined();
  });
});
