/** `GET` and `PUT /api/projects/{p}/morning-round/settings`; a `PUT` sends only the schedule. */
export interface RoundSchedule {
  readonly enabled: boolean;
  readonly days: 'working' | 'all';
  readonly start: '06:00' | '07:00' | '08:00';
}

export interface RoundMemberBudget {
  readonly instanceId: string;
  readonly roleId: string;
  readonly tokensLeft: number;
}

export interface RoundSettings extends RoundSchedule {
  readonly memberBudgets: readonly RoundMemberBudget[];
  readonly nextRunUtc: string | null;
}

/** An answer of another shape, such as an error page, is a failed read. */
export function roundSettings(answer: RoundSettings): RoundSettings {
  if (typeof answer?.enabled !== 'boolean' || typeof answer.start !== 'string') throw new Error('The answer holds no schedule.');
  return answer;
}

/** "today, 07:00", "tomorrow, 07:00" or "Thursday, 07:00"; null without a next run. */
export function nextRunText(settings: RoundSettings, now: Date): string | null {
  const at = new Date(settings.nextRunUtc ?? '');
  if (!settings.enabled || Number.isNaN(at.getTime())) return null;
  const day = (value: Date) => Date.UTC(value.getFullYear(), value.getMonth(), value.getDate());
  const days = Math.round((day(at) - day(now)) / 86_400_000);
  const name = days === 0 ? 'today' : days === 1 ? 'tomorrow' : at.toLocaleDateString('en-GB', { weekday: 'long' });
  return `${name}, ${at.toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit' })}`;
}
