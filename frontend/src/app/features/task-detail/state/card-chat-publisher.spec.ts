import { expect, it } from 'vitest';
import { cardTeam, resolvedCardTeam } from '../components/card-team/testing/card-team-fixtures';
import { openingStatements } from './card-chat-publisher';

it('opens with the first objection and the review lead, each once', () => {
  const roles = (statements: ReturnType<typeof openingStatements>) => statements.map(item => item.roleId);
  const team = cardTeam().statements;
  expect(roles(openingStatements(team))).toEqual(['quality-lead', 'review-lead']);
  expect(roles(openingStatements(resolvedCardTeam().statements))).toEqual(['review-lead']);
  const late = team.map(item => ({ ...item, state: item.roleId === 'cost-controller' ? 'does-not-fit' as const : 'fits' as const }));
  expect(roles(openingStatements(late))).toEqual(['cost-controller', 'review-lead']);
  expect(roles(openingStatements(team.map(item => ({ ...item, state: item.roleId === 'review-lead' ? 'objection' as const : 'fits' as const }))))).toEqual(['review-lead']);
  expect(openingStatements([])).toEqual([]);
});
