import { describe, expect, it } from 'vitest';
import { FINISHED, LEARNING, NOTES, PRICES, PROJECTS, STUDIO, WEBSITE, briefOf, numberOf, projectOf } from '../testing/project-fixtures';
import {
  byUrgency, byWorkspace, emptyStageText, leadNumber, lookText, measurable, nextStage, parseTarget, projectsLead, readProjectsBrief, shortenedText,
  successNumber, targetText, totalText, trendText, valueText, weekLabels,
} from './project-brief';

const warning = numberOf('answers', 'Answers', 90, 'percent', { state: 'warning' });

describe('the texts of the projects', () => {
  it('accepts only a brief', () => {
    expect(readProjectsBrief(briefOf([]))).not.toBeNull();
    expect(readProjectsBrief([])).toBeNull();
    expect(readProjectsBrief(null)).toBeNull();
  });

  it('says how many projects do well and which ones do not', () => {
    expect(projectsLead([])).toBeNull();
    expect(projectsLead([STUDIO])).toBe('The project does well.');
    expect(projectsLead([STUDIO, WEBSITE])).toBe('All two do well.');
    expect(projectsLead(PROJECTS)).toBe('Three of five do well. Learning site needs a look. Notes is not measured yet.');
    expect(projectsLead([LEARNING, { ...LEARNING, name: 'Shop' }])).toBe('Learning site and Shop need a look.');
    expect(projectsLead([STUDIO, LEARNING, LEARNING, LEARNING])).toBe('One of four does well. Three projects need a look.');
    expect(projectsLead([NOTES, NOTES])).toBe('Nothing is measured yet.');
  });

  it('names the stages that need a look', () => {
    expect(lookText(STUDIO)).toBeNull();
    const project = projectOf('P', 'P', 'w', { build: [{ ...warning, id: 'a' }], run: [warning], learn: [warning] });
    expect(lookText(project)).toBe('Look at Build, Run and Learn');
    expect(byUrgency([NOTES, STUDIO, LEARNING], 'build').map(entry => entry.name)).toEqual(['Learning site', 'Agent Studio', 'Notes']);
  });

  it('writes values and targets with their unit, and never a number nobody measured', () => {
    expect(valueText(null, 'cards')).toBe('Not measured');
    expect(valueText(1082, 'cards')).toBe('1,082');
    expect(valueText(99.95, 'percent')).toBe('99.95 %');
    expect(valueText(420, 'ms')).toBe('0.42 s');
    expect(valueText(1, 'hours')).toBe('1 hour');
    expect(targetText(2500, 'ms', 'lower')).toBe('at most 2.5 s');
  });

  it('reads a typed target in the unit of the server', () => {
    expect(parseTarget(' 99,5 ', 'percent')).toBe(99.5);
    expect(parseTarget('101', 'percent')).toBeNull();
    expect(parseTarget('2.5', 'ms')).toBe(2500);
    for (const text of ['', '-1', 'ten', '1e9', '1,000.5']) expect(parseTarget(text, 'cards')).toBeNull();
  });

  it('describes the last weeks without a guess', () => {
    expect(trendText([5, 4, 3, 2])).toBe('It has fallen for three weeks.');
    expect(trendText([5, 2, 3])).toBe('It is higher than the week before.');
    expect(trendText([3, 3])).toBe('It is the same as the week before.');
    expect(trendText([1, null, 3])).toBeNull();
    expect(trendText([3])).toBeNull();
    expect(trendText(undefined)).toBeNull();
    expect(weekLabels('2026-12-27T09:00:00Z', 3)).toEqual(['13 Dec', '20 Dec', '27 Dec']);
    expect(weekLabels(null, 1)).toEqual(['']);
  });

  it('lets the number speak that needs a look, then the measure of success', () => {
    expect(leadNumber(STUDIO, 'build')?.id).toBe('first-round');
    expect(leadNumber(projectOf('P', 'P', 'w', { run: [FINISHED, warning] }), 'run')?.id).toBe('answers');
    expect(leadNumber(NOTES, 'run')).toBeNull();
    const unmeasured = { ...NOTES, success: { ...LEARNING.success!, value: null, verdict: 'not-measured' as const } };
    expect(successNumber(unmeasured)).toMatchObject({ value: null, state: 'none', target: 20 });
    expect(measurable(PRICES).map(number => number.id)).toEqual(['finished-cards', 'versions', 'answers']);
  });

  it('says why a stage has no numbers', () => {
    expect(emptyStageText(STUDIO, 'build')).toBeNull();
    expect(emptyStageText(STUDIO, 'use')).toBe('Nobody measures this stage yet.');
    expect(emptyStageText(NOTES, 'release')).toContain('could not read');
    const left = { ...STUDIO, stages: STUDIO.stages.map(stage => ({ ...stage, numbers: [] })) };
    expect(emptyStageText(left, 'build')).toContain('left out');
    expect(shortenedText(briefOf([]))).toBeNull();
    expect(shortenedText(briefOf([], { shortened: 'numbers' }))).toContain('most important');
  });

  it('gives one value per stage and never rounds up to a full score', () => {
    const brief = briefOf([STUDIO]);
    expect(totalText(brief, 'run').value).toBe('99.9 %');
    expect(totalText(brief, 'learn').value).toBeNull();
    expect(nextStage('learn')).toBe('build');
  });

  it('groups by workspace and loses no project', () => {
    expect(byWorkspace(briefOf(PROJECTS)).map(group => [group.name, group.projects.length])).toEqual([['Agent Studio', 3], ['Learning', 2]]);
    expect(byWorkspace(briefOf(PROJECTS, { workspaces: [] })).map(group => group.projects.length)).toEqual([5]);
  });
});
