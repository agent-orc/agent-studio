import type { RoundProject } from './round-project';
import { ready, type RoundSeat } from './round-seat';

/** The server takes no longer text. */
const MAX_LENGTH = 12_000;

/** What the page of a member shows, as the text the member answers from. */
export function pageText(seat: RoundSeat, project: RoundProject, now: Date): string {
  const member = ready(seat.member);
  const figure = ready(seat.figure);
  const report = member && ready(member.report);
  const goals = member && ready(member.goals);
  const lines = [
    `Project: ${project.name}`,
    `Now: ${now.toLocaleString('en-GB', { dateStyle: 'full', timeStyle: 'short' })}`,
    `Role: ${seat.role.title}. ${seat.role.line}`,
    figure ? `${seat.role.figureLabel}: ${[figure.value, figure.unit].filter(Boolean).join(' ')} (${figure.note})`
      : `${seat.role.figureLabel}: not available on the page`,
    report ? `Latest report, ${report.date}${report.age ? `, ${report.age}` : ''}${report.status ? `, status ${report.status.label}` : ''}: ${report.sentence}`
      : member?.report.state === 'ready' ? 'Latest report: none yet' : 'Latest report: not available on the page',
  ];
  if (goals) {
    lines.push('', 'Goals this member answers for:', ...goals.length
      ? goals.map(goal => `- ${goal.key} ${goal.title}: ${goal.state}${goal.note ? `, ${goal.note}` : ''}`) : ['- none in this project']);
  }
  if (figure) {
    lines.push('', `${figure.rowsTitle}:`, ...figure.rows.length
      ? figure.rows.map(row => `- ${[row.label, row.text, row.meta, row.state?.label].filter(Boolean).join(' | ')}`) : ['- nothing to show']);
  }
  return lines.join('\n').slice(0, MAX_LENGTH);
}
