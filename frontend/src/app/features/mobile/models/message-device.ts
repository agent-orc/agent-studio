/** `question` shows the text of a question on the phone, `number` only how many wait. */
export type MessageMode = 'question' | 'number';

/** Local times such as `22:00`. */
export interface QuietTime {
  readonly from: string;
  readonly to: string;
  readonly enabled: boolean;
}

export interface MessageSettings {
  readonly mode: MessageMode;
  readonly quietTime: QuietTime;
}

export const DEFAULT_MESSAGE_SETTINGS: MessageSettings = {
  mode: 'question', quietTime: { from: '22:00', to: '07:00', enabled: true },
};

/** The phone of this session, as the server answers it. */
export interface MessageDevice extends MessageSettings {
  readonly id: string;
  readonly current: boolean;
}

/** What this device remembers of its registration. The person guards against another account in the same browser. */
export interface KeptRegistration extends MessageSettings {
  readonly person: string;
  readonly endpoint: string;
}

/** The answer of `GET /api/operator/push`. */
export interface MessageAnswer {
  readonly publicKey: string;
  readonly devices: readonly MessageDevice[];
}

export function readMessageAnswer(value: unknown): MessageAnswer | null {
  const answer = value as Partial<MessageAnswer> | null;
  return typeof answer?.publicKey === 'string' && Array.isArray(answer.devices) ? answer as MessageAnswer : null;
}

export function readKeptRegistration(text: string | null): KeptRegistration | null {
  if (!text) return null;
  try {
    const kept = JSON.parse(text) as Partial<KeptRegistration> | null;
    return typeof kept?.person === 'string' && typeof kept.endpoint === 'string' && !!kept.mode && !!kept.quietTime
      ? kept as KeptRegistration : null;
  } catch { return null; }
}

/** The subscription was made for this public key of the server; one for an older key gets no messages. */
export function madeForKey(subscription: PushSubscription, publicKey: string): boolean {
  const key = subscription.options?.applicationServerKey;
  if (!key) return true;
  const text = btoa(String.fromCharCode(...new Uint8Array(key)));
  return text.replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '') === publicKey.replace(/=+$/, '');
}
