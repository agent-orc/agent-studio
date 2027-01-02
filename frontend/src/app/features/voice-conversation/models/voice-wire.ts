/** The messages of the Gemini Live API that the conversation uses (https://ai.google.dev/api/live). */

/** The address for a single-use token; a key of the project does not fit it. */
export const VOICE_SERVICE =
  'wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContentConstrained';

/** When the model speaks about a tool result: as soon as nobody speaks, or not at all. */
export type ToolScheduling = 'WHEN_IDLE' | 'SILENT';

export interface ToolCall {
  readonly id: string;
  readonly name: string;
  readonly args: Readonly<Record<string, unknown>>;
}

/** What one message of the service says. */
export interface VoiceEvent {
  readonly ready: boolean;
  /** Spoken parts, base64 PCM. */
  readonly speech: readonly string[];
  /** What the person said, as far as it was understood by now. */
  readonly heard: string;
  /** What the model said. */
  readonly said: string;
  readonly interrupted: boolean;
  readonly turnComplete: boolean;
  readonly calls: readonly ToolCall[];
}

export function setupMessage(setup: object): string {
  return JSON.stringify({ setup });
}

export function speechMessage(base64: string): string {
  return JSON.stringify({ realtimeInput: { audio: { data: base64, mimeType: 'audio/pcm;rate=16000' } } });
}

/** The microphone is off for now; the next speech opens the stream again. */
export function speechEndMessage(): string {
  return JSON.stringify({ realtimeInput: { audioStreamEnd: true } });
}

export function typedMessage(text: string): string {
  return JSON.stringify({ realtimeInput: { text } });
}

export function toolAnswer(call: ToolCall, response: { result: string } | { error: string }, scheduling: ToolScheduling): string {
  return JSON.stringify({ toolResponse: { functionResponses: [{ id: call.id, name: call.name, response, scheduling }] } });
}

interface RawMessage {
  setupComplete?: object;
  serverContent?: {
    modelTurn?: { parts?: { inlineData?: { data?: string } }[] };
    inputTranscription?: { text?: string };
    outputTranscription?: { text?: string };
    interrupted?: boolean;
    turnComplete?: boolean;
  };
  toolCall?: { functionCalls?: { id?: string; name?: string; args?: Record<string, unknown> }[] };
}

/** Reads one message, which arrives as text or as bytes; null for anything else than JSON. */
export function readMessage(data: string | ArrayBuffer): VoiceEvent | null {
  let raw: RawMessage | null;
  try {
    raw = JSON.parse(typeof data === 'string' ? data : new TextDecoder().decode(data)) as RawMessage | null;
  } catch {
    return null;
  }
  if (!raw || typeof raw !== 'object') return null;
  const content = raw.serverContent;
  return {
    ready: !!raw.setupComplete,
    speech: (content?.modelTurn?.parts ?? []).flatMap(part => part.inlineData?.data ?? []),
    heard: content?.inputTranscription?.text ?? '',
    said: content?.outputTranscription?.text ?? '',
    interrupted: !!content?.interrupted,
    turnComplete: !!content?.turnComplete,
    calls: (raw.toolCall?.functionCalls ?? []).map(call => ({ id: call.id ?? '', name: call.name ?? '', args: call.args ?? {} })),
  };
}
