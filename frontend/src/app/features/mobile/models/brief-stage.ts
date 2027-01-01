/** The five stages of a project, in the order of the loop. */
export const BRIEF_STAGES = ['build', 'release', 'run', 'use', 'learn'] as const;
export type BriefStageId = typeof BRIEF_STAGES[number];

export function isBriefStage(value: string | undefined): value is BriefStageId {
  return (BRIEF_STAGES as readonly string[]).includes(value ?? '');
}
