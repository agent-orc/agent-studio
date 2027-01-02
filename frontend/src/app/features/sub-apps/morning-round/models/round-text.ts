export const DAY_MS = 86_400_000;

export function counted(count: number, one: string, many: string): string {
  return `${count} ${count === 1 ? one : many}`;
}

/** "Monday, 22 December", with the year when it is another one. */
export function dayText(at: Date, now: Date): string {
  return at.toLocaleDateString('en-GB', {
    weekday: 'long', day: 'numeric', month: 'long', ...(at.getFullYear() === now.getFullYear() ? {} : { year: 'numeric' }),
  });
}

export function clock(at: Date): string {
  return at.toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit' });
}

/** "Thursday 09:00". */
export function weekdayTime(at: Date): string {
  return `${at.toLocaleDateString('en-GB', { weekday: 'long' })} ${clock(at)}`;
}

/** Calendar days between two moments on this device. */
export function daysBetween(at: Date, now: Date): number {
  const day = (value: Date) => Date.UTC(value.getFullYear(), value.getMonth(), value.getDate());
  return Math.round((day(now) - day(at)) / DAY_MS);
}

/** "Today, 07:12", "Yesterday, 18:30" or "Monday, 22 December". */
export function momentText(at: Date, now: Date): string {
  const days = daysBetween(at, now);
  return days === 0 ? `Today, ${clock(at)}` : days === 1 ? `Yesterday, ${clock(at)}` : dayText(at, now);
}

/** "Today 07:24", "Friday 07:00", or the day when it is a week or more away. */
export function shortMoment(at: Date, now: Date): string {
  const days = daysBetween(at, now);
  return days === 0 ? `Today ${clock(at)}` : Math.abs(days) < 7 ? weekdayTime(at) : dayText(at, now);
}

/** The local day `yyyy-MM-dd` as a date on this device. */
export function dayOf(iso: string): Date {
  const [year, month, day] = iso.split('-').map(Number);
  return new Date(year, month - 1, day);
}

/** "Report of Friday", or null for a text of today. */
export function reportDay(at: Date, now: Date): string | null {
  const days = daysBetween(at, now);
  return days === 0 ? null : `Report of ${days < 7 ? at.toLocaleDateString('en-GB', { weekday: 'long' }) : dayText(at, now)}`;
}

/** When an answer is due: "Answer today", "Answer by Friday, 1 January". Midnight UTC stands for the whole day. */
export function deadlineText(dueAt: string, now: Date): string {
  const at = new Date(dueAt);
  const wholeDay = at.getUTCHours() === 0 && at.getUTCMinutes() === 0;
  const day = wholeDay ? new Date(at.getUTCFullYear(), at.getUTCMonth(), at.getUTCDate()) : at;
  const days = -daysBetween(day, now);
  if (days < 0 || (!wholeDay && at < now)) return `Overdue since ${days === 0 ? clock(at) : dayText(day, now)}`;
  if (days === 0) return wholeDay ? 'Answer today' : `Answer by ${clock(at)}`;
  return `Answer by ${days === 1 ? 'tomorrow' : dayText(day, now)}`;
}

/** A moment with its time, also when it is some days ago: "Friday, 25 December, 07:40". */
export function stampText(at: Date, now: Date): string {
  return [0, 1].includes(daysBetween(at, now)) ? inSentence(momentText(at, now)) : `${dayText(at, now)}, ${clock(at)}`;
}

/** A moment inside a sentence: "today, 07:12". */
export function inSentence(moment: string): string {
  return moment.replace(/^(?:Today|Yesterday)/, word => word.toLowerCase());
}

/** An amount of time in its largest useful unit, for example 7.1 h. */
export function amountOfTime(milliseconds: number): { readonly value: string; readonly unit: string } {
  const minutes = Math.max(0, milliseconds) / 60_000;
  const [amount, unit] = minutes < 59.5 ? [Math.round(minutes), 'min']
    : minutes < 48 * 60 ? [Math.round(minutes / 6) / 10, 'h'] : [Math.round(minutes / 144) / 10, 'days'];
  return { value: String(amount), unit };
}

/** How long something waits, in whole hours or days: "5 hours", "3 days". */
export function waitText(milliseconds: number): string {
  const hours = Math.floor(Math.max(0, milliseconds) / 3_600_000);
  return hours < 1 ? 'less than an hour' : hours < 24 ? counted(hours, 'hour', 'hours') : counted(Math.floor(hours / 24), 'day', 'days');
}
