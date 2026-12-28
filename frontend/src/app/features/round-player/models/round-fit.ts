import type { SpeechMember } from './round-speech';

/** Silence between two parts of a member, and between two members, in seconds. */
export const PART_PAUSE = 0.35;
export const MEMBER_PAUSE = 0.7;
/** The round may be this much longer than the chosen time. */
const TOLERANCE = 0.5;
export const STEP_SECONDS = 5;
const MAX_PARTS = 4;

/** The fewest and the most parts a member may get. */
interface PartRange {
  readonly min: number;
  readonly max: number;
}

export function partSeconds(member: SpeechMember, part: number): number {
  return member.parts[part].seconds / member.rate;
}

/** Length of the first `count` parts of a member with the pauses between them. */
export function memberSeconds(member: SpeechMember, count: number): number {
  let total = Math.max(0, count - 1) * PART_PAUSE;
  for (let part = 0; part < count; part++) total += partSeconds(member, part);
  return total;
}

/** Length of a round in which each member speaks the planned number of parts. */
export function planSeconds(members: readonly SpeechMember[], plan: readonly number[]): number {
  return members.reduce((total, member, index) => total + memberSeconds(member, plan[index]), Math.max(0, members.length - 1) * MEMBER_PAUSE);
}

/** A fixed length is kept; every other member speaks one to four parts. */
export function partRange(member: SpeechMember): PartRange {
  const available = Math.min(MAX_PARTS, member.parts.length);
  const fixed = member.fixedParts && Math.min(member.fixedParts, available);
  return { min: fixed ?? 1, max: fixed ?? available };
}

/**
 * Number of parts per member for the chosen time. Everybody starts with the
 * fewest parts; then the second to fourth parts are added in the order of the
 * members, each one only when the round still fits.
 */
export function fitRound(members: readonly SpeechMember[], seconds: number, ranges: readonly PartRange[] = members.map(partRange)): number[] {
  const plan = ranges.map(range => range.min);
  let total = planSeconds(members, plan);
  for (let level = 2; level <= MAX_PARTS; level++) {
    members.forEach((member, index) => {
      if (plan[index] !== level - 1 || ranges[index].max < level) return;
      const longer = total + PART_PAUSE + partSeconds(member, level - 1);
      if (longer > seconds + TOLERANCE) return;
      plan[index] = level;
      total = longer;
    });
  }
  return plan;
}

/** The slider from the shortest to the longest round, on whole steps so that both ends can be reached. */
export function timeRange(members: readonly SpeechMember[]): PartRange {
  const ranges = members.map(partRange);
  return {
    min: Math.floor(planSeconds(members, ranges.map(range => range.min)) / STEP_SECONDS) * STEP_SECONDS,
    max: Math.ceil(planSeconds(members, ranges.map(range => range.max)) / STEP_SECONDS) * STEP_SECONDS,
  };
}

/** "1:15". */
export function clockText(seconds: number): string {
  const whole = Math.round(seconds);
  return `${Math.floor(whole / 60)}:${String(whole % 60).padStart(2, '0')}`;
}

/** "1 minute 15 seconds", for a screen reader. */
export function spokenTime(seconds: number): string {
  const whole = Math.round(seconds);
  const amount = (value: number, unit: string) => value ? [`${value} ${unit}${value === 1 ? '' : 's'}`] : [];
  return [...amount(Math.floor(whole / 60), 'minute'), ...amount(whole % 60, 'second')].join(' ') || '0 seconds';
}
