/** The voice conversation of a project (AGT-5520): the answer of `GET` and `PUT` on its setting. */
export interface VoiceConversationState {
  readonly enabled: boolean;
  /** Whether the server has a Google key; the key itself never leaves it. */
  readonly keyStored: boolean;
  /** Only the Owner changes the setting and talks. */
  readonly canEdit: boolean;
}

/** Name of the Google key in the workspace secrets. */
export const VOICE_KEY_NAME = 'AGENT_STUDIO_GEMINI_API_KEY';

export function voiceConversationUrl(projectName: string): string {
  return `/api/projects/${encodeURIComponent(projectName)}/voice-conversation`;
}
