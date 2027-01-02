import type { CliOutputLine } from '../../../../models/task.model';
import type { TaskTimelineEvent } from '../../../../domain/tasks/task-timeline-event';
import { byDay, cardEvents, eventsAt } from './card-events.util';

const event = (kind: string, actor: string, details: Record<string, string> = {}, ts = '2026-12-25T08:00:00Z', summary = ''): TaskTimelineEvent =>
  ({ ts, kind, actor, summary, details }) as TaskTimelineEvent;
const only = (item: TaskTimelineEvent, user: Parameters<typeof cardEvents>[2] = null) => cardEvents([item], [], user)[0];
const MEMBER = { id: 'u1', username: 'robin', displayName: 'Robin' };

describe('cardEvents', () => {
  it.each([
    ['prompt_created', 'important'], ['brief_check_findings', 'important'], ['agent_run_finished', 'important'],
    ['quality_loop_reopened', 'important'], ['orchestrator_escalated', 'important'], ['human_review_decided', 'important'],
    ['merged_in', 'important'], ['agent_run_started', 'steps'], ['post_step_finished', 'steps'],
    ['runner_slot_admission', 'everything'], ['execution_context', 'everything'], ['a_kind_of_tomorrow', 'everything'],
  ])('%s is %s', (kind, level) => {
    expect(only(event(kind, 'system')).level).toBe(level);
  });

  it('a move by a person or to Completed is important, a move by Studio is a step', () => {
    const move = (actor: string, to: string) => only(event('lane_changed', actor, { from: '4-auto-review', to })).level;

    expect(move('human:robin', '2-ready')).toBe('important');
    expect(move('system', '6-completed')).toBe('important');
    expect(move('system', '2-ready')).toBe('steps');
  });

  it('names the reader You and another member by name', () => {
    const decided = event('human_review_decided', 'human:robin');

    expect(only(decided).who).toBe('You');
    expect(only(decided, MEMBER).who).toBe('You');
    expect(only(decided, { ...MEMBER, id: 'u2', username: 'kim', displayName: 'Kim' }).who).toBe('robin');
  });

  it('names the agent, the review, the brief check and Studio', () => {
    expect(only(event('agent_run_finished', 'agent')).who).toBe('Agent');
    expect(only(event('quality_loop_reopened', 'quality-loop')).who).toBe('Review');
    expect(only(event('brief_check_passed', 'system')).who).toBe('Brief check');
    expect(only(event('merged_in', 'system')).who).toBe('Studio');
  });

  it('says how a run ended, and does not repeat a title in its summary', () => {
    expect(only(event('agent_run_finished', 'agent', { status: 'failed', durationSeconds: '3000' })).sentence).toBe('Run failed after 50m');
    expect(only(event('merged_in', 'system', {}, undefined, 'Merged into main.')).sentence).toBe('Merged into main.');
  });

  it('keeps the reason for the opened row', () => {
    const stopped = only(event('orchestrator_escalated', 'orchestrator', { reason: 'The host lost its connection.' }, undefined, 'Escalated to human.'));

    expect(stopped.more.join(' ')).toContain('The host lost its connection.');
  });

  it('adds the steps of the agent and lets each level contain the one before it', () => {
    const log = [{ timestamp: '2026-12-25T09:00:00Z', stream: 'stdout', text: 'Reading the brief' }] as CliOutputLine[];
    const events = cardEvents([event('prompt_created', 'human'), event('execution_context', 'system')], log, null);

    expect(events[0]).toMatchObject({ who: 'Agent', level: 'steps' });
    expect((['important', 'steps', 'everything'] as const).map(level => eventsAt(events, level).length)).toEqual([1, 2, 3]);
  });

  it('puts the newest day and row first', () => {
    const days = byDay(cardEvents([
      event('prompt_created', 'human', {}, '2026-12-25T08:00:00Z'), event('agent_run_started', 'agent', {}, '2026-12-26T08:00:00Z'),
      event('agent_run_finished', 'agent', {}, '2026-12-26T12:00:00Z'),
    ], [], null));

    expect(days.map(day => [day.day, day.events.length])).toEqual([['26 Dec', 2], ['25 Dec', 1]]);
    expect(Date.parse('2026-12-26T12:00:00Z')).toBe(days[0].events[0].at);
  });
});
