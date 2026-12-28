/** Times and ages in plain words, for every phone page. */

export function count(value: number, unit: string): string {
  return `${value} ${unit}${value === 1 ? '' : 's'}`;
}

/** "24 minutes", "3 hours", "2 days". */
export function duration(minutes: number): string {
  if (minutes < 1) return 'less than a minute';
  if (minutes < 120) return count(minutes, 'minute');
  const hours = Math.floor(minutes / 60);
  return hours < 48 ? count(hours, 'hour') : count(Math.floor(hours / 24), 'day');
}

/** How old the data is: "just now" or "3 minutes ago". */
export function age(milliseconds: number): string {
  const minutes = Math.floor(milliseconds / 60_000);
  return minutes < 1 ? 'just now' : `${duration(minutes)} ago`;
}

function parts(at: Date, timeZone: string, options: Intl.DateTimeFormatOptions): string {
  return new Intl.DateTimeFormat('en-GB', { timeZone, ...options }).format(at);
}

function time(at: Date, timeZone: string): string {
  return parts(at, timeZone, { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' });
}

function sameDay(left: Date, right: Date, timeZone: string): boolean {
  const day = (at: Date) => parts(at, timeZone, { year: 'numeric', month: '2-digit', day: '2-digit' });
  return day(left) === day(right);
}

/** "13:00" today, "Tuesday, 13:00" within a week, otherwise "3 December, 13:00". */
export function moment(value: string, now: Date, timeZone: string): string {
  const at = new Date(value);
  if (sameDay(at, now, timeZone)) return time(at, timeZone);
  const near = Math.abs(at.getTime() - now.getTime()) < 6.5 * 86_400_000;
  const day = parts(at, timeZone, near ? { weekday: 'long' } : { day: 'numeric', month: 'long' });
  return `${day}, ${time(at, timeZone)}`;
}
