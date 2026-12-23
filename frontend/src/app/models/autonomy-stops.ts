export interface AutonomyStop {
  level: number;
  name: string;
  desc: string;
}

/** ADR-0026 autonomy stops; Project Settings shows the same labels. */
export const AUTONOMY_STOPS: readonly AutonomyStop[] = [
  { level: 0, name: 'Manual', desc: 'Orchestrator never moves a task forward without a human click. Queue may be empty.' },
  { level: 1, name: 'Cautious', desc: 'Orchestrator may sharpen prompts once. Every borderline task is bounced to NeedsClar for clarification.' },
  { level: 2, name: 'Balanced', desc: 'Default. Orchestrator iterates up to 3 times and decides on clear cases. Bounces only the genuinely-unclear.' },
  { level: 3, name: 'Confident', desc: 'Orchestrator decides on most cases. Cap-exit raises a supervisor advisory instead of bouncing.' },
  { level: 4, name: 'Fully auto', desc: 'Never bounces. Unclear tasks ship to Ready with a [supervisor] chat-note. Queue is never allowed to stall on ambiguity.' },
];

