import type { StatusTone } from '@studio/ui';

export interface TeamMemberRunRefusal { reason: string; reasonText: string }
export interface TeamMemberRunAccepted { state: 'planned'; requestedAtUtc: string }
interface TeamMemberRun {
  state: 'planned' | 'waiting' | 'running' | 'completed' | 'failed'; plannedAtUtc: string;
  reason?: string | null; reasonText?: string | null; host?: string | null;
  startedAtUtc?: string | null; finishedAtUtc?: string | null; reportTitle?: string | null;
}
export interface TeamMemberLatestRun { refusal: TeamMemberRunRefusal | null; run: TeamMemberRun | null }

/** The words for the latest run. The reason code never appears; the server sends its sentence. */
export function runLine(latest: TeamMemberLatestRun | null, refused: TeamMemberRunRefusal | null,
  time: (at: string) => string): { tone: StatusTone; label: string } | null {
  if (refused) return { tone: 'warning', label: refused.reasonText };
  const blocked = latest?.refusal;
  if (blocked?.reason === 'role-without-sessions') return { tone: 'neutral', label: blocked.reasonText };
  const run = latest?.run;
  switch (run?.state) {
    case 'planned': return { tone: 'info', label: 'Planned' };
    case 'waiting': return { tone: 'warning', label: `Waits: ${run.reasonText}` };
    case 'running': return { tone: 'running', label: ['Runs', run.host ? `on ${run.host}` : '',
      run.startedAtUtc ? `since ${time(run.startedAtUtc)}` : ''].filter(Boolean).join(' ') };
    case 'completed': return { tone: 'success', label: run.reportTitle ? `Done: ${run.reportTitle}` : 'Done' };
    case 'failed': return { tone: 'danger', label: `Failed: ${run.reasonText}` };
    default: return blocked ? { tone: 'neutral', label: blocked.reasonText } : null;
  }
}
