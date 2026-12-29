import { describe, expect, it } from 'vitest';
import recorded from '../../../../../../../testdata/speech-voices.json';
import { VOICE_GROUPS, roleVoice, suggestedVoices } from './voices';

describe('voices', () => {
  const all: readonly string[] = VOICE_GROUPS.flatMap(group => group.voices);

  it('offers the voices the server accepts, each once', () => {
    expect([...all].sort()).toEqual(recorded.voices);
  });

  it('starts with the voice the server gives the role', () => {
    for (const [role, voice] of Object.entries(recorded.roles)) expect(roleVoice(role), role).toBe(voice);
  });

  it('suggests three voices to every member, and no voice to two roles of the round', () => {
    const round = Object.keys(recorded.roles).slice(0, 6).flatMap(role => suggestedVoices(role, 0));
    expect(new Set(round).size).toBe(18);
    for (let place = 0; place < 14; place++) {
      const voices = suggestedVoices('design-lead', place);
      expect(new Set(voices).size, `place ${place}`).toBe(3);
      expect(voices.filter(voice => !all.includes(voice))).toEqual([]);
    }
  });
});
