import type { MemberTone } from '../../../../domain/team/team-presentation';

/** The sliders with the word of each end, in the order of the page and of the text. */
export const TONE_SLIDERS = [
  { key: 'warmth', label: 'Warmth', low: 'cool', high: 'warm' },
  { key: 'directness', label: 'Directness', low: 'careful', high: 'direct' },
  { key: 'scepticism', label: 'Scepticism', low: 'trusting', high: 'sceptical' },
  { key: 'humour', label: 'Humour', low: 'serious', high: 'dry humour' },
  { key: 'length', label: 'Length', low: 'brief', high: 'detailed' },
  { key: 'formality', label: 'Formality', low: 'casual', high: 'formal' },
] as const satisfies readonly { key: keyof MemberTone; label: string; low: string; high: string }[];
export type ToneSlider = (typeof TONE_SLIDERS)[number];

const LOW_TO = 34;
const HIGH_FROM = 66;

/** The word a slider adds; null in the middle, where it adds none. */
export function toneWord(slider: ToneSlider, value: number): string | null {
  return value <= LOW_TO ? slider.low : value >= HIGH_FROM ? slider.high : null;
}

/** One line without control characters, as the team file accepts it. */
export function oneLine(text: string): string {
  return text.replace(/[\s\p{Cc}]+/gu, ' ').trim();
}

/**
 * The style text a member writes by: "Tone: <words>. Habit: <habit>.", without the parts that are
 * empty. With a habit of at most 160 characters it stays below the 240 of the team file.
 * The cases stand in `testdata/presentation-style-text.json`.
 */
export function presentationStyleText(tone: Partial<MemberTone>, habit: string): string {
  const words = TONE_SLIDERS.flatMap(slider => toneWord(slider, tone[slider.key] ?? 50) ?? []);
  const sentence = oneLine(habit).replace(/[\s.]+$/, '');
  return [
    words.length ? `Tone: ${words.join(', ')}.` : '',
    sentence ? `Habit: ${sentence}${/[!?]$/.test(sentence) ? '' : '.'}` : '',
  ].filter(Boolean).join(' ');
}
