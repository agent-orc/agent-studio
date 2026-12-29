import { describe, expect, it } from 'vitest';
import { readMessage, toolAnswer } from './voice-wire';

describe('voice messages', () => {
  it('reads every part of a message, as text and as bytes', () => {
    const message = JSON.stringify({
      serverContent: {
        modelTurn: { parts: [{ inlineData: { data: 'AAA=' } }, { text: 'x' }, { inlineData: { data: 'BBB=' } }] },
        inputTranscription: { text: 'How many ' }, outputTranscription: { text: 'Four' }, interrupted: true, turnComplete: true,
      },
    });
    for (const data of [message, new TextEncoder().encode(message).buffer as ArrayBuffer]) {
      expect(readMessage(data)).toEqual({
        ready: false, speech: ['AAA=', 'BBB='], heard: 'How many ', said: 'Four', interrupted: true, turnComplete: true, calls: [],
      });
    }
  });

  it('reads the start and a tool call', () => {
    expect(readMessage('{"setupComplete":{}}')?.ready).toBe(true);
    expect(readMessage('{"toolCall":{"functionCalls":[{"id":"1","name":"look_up","args":{"question":"Q"}}]}}')?.calls)
      .toEqual([{ id: '1', name: 'look_up', args: { question: 'Q' } }]);
  });

  it('ignores what is no message', () => {
    expect(readMessage('nothing')).toBeNull();
    expect(readMessage('null')).toBeNull();
    expect(readMessage('{"usageMetadata":{}}')?.calls).toEqual([]);
  });

  it('answers a call with its id and a time to speak', () => {
    expect(JSON.parse(toolAnswer({ id: '1', name: 'look_up', args: {} }, { result: 'Ready.' }, 'WHEN_IDLE'))).toEqual({
      toolResponse: { functionResponses: [{ id: '1', name: 'look_up', response: { result: 'Ready.' }, scheduling: 'WHEN_IDLE' }] },
    });
  });
});
