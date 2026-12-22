import { exampleBoard, exampleCard, exampleGoal } from './testing/goal-page.fixture';
import { boardCards, cardsByMilestone, elapsedLabel, goalCards } from './goal-cards.model';

describe('goal cards model', () => {
  it('reads each board card once and keeps the cards of the goal', () => {
    const board = exampleBoard();
    board.review = [...board.escalated];
    const cards = goalCards(boardCards(board), 'MEMO-G10');
    expect(cards.map(card => card.key).sort()).toEqual(['MEMO-36', 'MEMO-39', 'MEMO-42', 'MEMO-44']);
  });

  it('groups cards under their milestone by due date, then unknown milestones, then No milestone', () => {
    const cards = [...goalCards(boardCards(exampleBoard()), 'MEMO-G10'),
      exampleCard('MEMO-60', '0-backlog', '2027-01-14T08:00:00Z', { key: 'MEMO-G10', milestone: 'M9' })];
    const groups = cardsByMilestone(cards, exampleGoal().milestones);
    expect(groups.map(group => [group.id, group.cards.map(card => card.key)])).toEqual([
      ['M1', ['MEMO-36']],
      ['M2', ['MEMO-42', 'MEMO-44']],
      ['M3', []],
      ['M9', ['MEMO-60']],
      ['none', ['MEMO-39']],
    ]);
    expect(groups.find(group => group.id === 'M9')?.title).toBeNull();
    expect(groups.at(-1)?.title).toBe('No milestone');
  });

  it('leaves out No milestone when every card names one', () => {
    const groups = cardsByMilestone([exampleCard('MEMO-1', '2-ready', '2027-01-14T08:00:00Z', { key: 'MEMO-G10', milestone: 'M1' })], []);
    expect(groups.map(group => group.id)).toEqual(['M1']);
  });

  it('labels elapsed time in minutes, hours and days', () => {
    const now = Date.parse('2027-01-20T08:00:00Z');
    expect(elapsedLabel('2027-01-20T07:20:00Z', now)).toBe('40 min');
    expect(elapsedLabel('2027-01-19T06:00:00Z', now)).toBe('26 h');
    expect(elapsedLabel('2027-01-14T08:00:00Z', now)).toBe('6 d');
    expect(elapsedLabel(null, now)).toBeNull();
    expect(elapsedLabel('not a date', now)).toBeNull();
  });
});
