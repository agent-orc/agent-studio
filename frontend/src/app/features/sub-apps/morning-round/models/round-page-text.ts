import type { RoundPageText } from './round-page';
import type { RoundProject } from './round-project';
import { ready, type RoundSeat } from './round-seat';

/** The server takes no longer text. */
const MAX_LENGTH = 12_000;

function moment(at: Date): string {
  return at.toLocaleString('en-GB', { dateStyle: 'full', timeStyle: 'short' });
}

/** The written report with its prepared questions, as the page shows it. */
function writtenLines(text: RoundPageText): string[] {
  return [
    `Report, written ${moment(new Date(text.writtenAtUtc))}: ${text.headline}`,
    ...text.parts.map(part => part.title ? `${part.title}: ${part.text}` : part.text),
    ...text.questions.flatMap(row => [`Question: ${row.question}`, `Answer: ${row.answer}`]),
  ];
}

/** What the page of a member shows, as the text the member answers from. `text` is null while the round has none. */
export function pageText(seat: RoundSeat, project: RoundProject, text: RoundPageText | null, now: Date): string {
  const member = ready(seat.member);
  const figure = ready(seat.figure);
  const report = member && ready(member.report);
  const lines = [
    `Project: ${project.name}`,
    `Now: ${moment(now)}`,
    `Role: ${seat.role.title}. ${seat.role.line}`,
    figure ? `${seat.role.figureLabel}: ${[figure.value, figure.unit].filter(Boolean).join(' ')} (${figure.note})`
      : `${seat.role.figureLabel}: not available on the page`,
    ...text ? writtenLines(text) : [report ? `Latest report, ${report.date}${report.age ? `, ${report.age}` : ''}${report.status ? `, status ${report.status.label}` : ''}: ${report.sentence}`
      : member?.report.state === 'ready' ? 'Latest report: none yet' : 'Latest report: not available on the page'],
  ];
  if (figure) {
    lines.push('', `${figure.rowsTitle}:`, ...figure.rows.length
      ? figure.rows.map(row => `- ${[row.label, row.text, row.meta, row.state?.label].filter(Boolean).join(' | ')}`) : ['- nothing to show']);
  }
  return lines.join('\n').slice(0, MAX_LENGTH);
}
