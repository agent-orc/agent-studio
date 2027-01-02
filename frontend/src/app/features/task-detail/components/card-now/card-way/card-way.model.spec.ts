import { describe, expect, it } from 'vitest';
import type { CardFiguresView } from '../../../../../models/card-figures.model';
import type { TaskInfo } from '../../../../../models/task.model';
import { cardFigures, emptyCardFigures } from '../../card-figures/testing/card-figures-fixtures';
import { cardNow } from '../card-now.model';
import { cardWay } from './card-way.model';

const base = cardFigures().delivery;
function way(state: string, figures: CardFiguresView | null, extra: Record<string, unknown> = {}, running = false): string[] {
  const info = { id: 'AGT-1', state, projectName: 'demo', ...extra } as unknown as TaskInfo;
  const now = cardNow({ info, running, escalated: state === '5e-escalated', delivery: figures?.delivery ?? null });
  return cardWay(info, now, figures).map(step => `${step.label} ${step.state}${step.note ? ` (${step.note})` : ''}`);
}
const delivered = (extra: Partial<typeof base>) => cardFigures({ delivery: { ...base, since: '2026-12-28T11:58:00', ...extra } });

describe('cardWay (AGT-5867)', () => {
  it('a card before its first run waits for a host at Build', () => {
    expect(way('2-ready', emptyCardFigures())).toEqual(['Brief done', 'Build now (Host)', 'Review open', 'Merge open', 'Accept open', 'Live open']);
  });

  it('a card with gaps in its brief stands at Brief', () => {
    expect(way('2-ready', emptyCardFigures(), { briefCheck: { status: 'findings', findings: [{}] } })[0]).toBe('Brief now (You)');
  });

  it('a repair run stands at Build again', () => {
    expect(way('3-progress', delivered({ state: 'delivered' }), { commits: [{}], reviewProjection: { rounds: 1, blockingAspects: [] } }, true))
      .toEqual(['Brief done', 'Build now (Agent)', 'Review open', 'Merge open', 'Accept open', 'Live open']);
  });

  it('a card that waits for the person names the person, the merge and the second check', () => {
    expect(way('5-human-review', delivered({}), { reviewProjection: { rounds: 2, blockingAspects: [] } })).toEqual(
      ['Brief done', 'Build done', 'Review done (Checked again)', 'Merge done (28 Dec, 11:58)', 'Accept now (You)', 'Live open (With the next deploy)']);
  });

  it('a card whose merge is missing stands at Merge', () => {
    expect(way('5-human-review', delivered({ state: 'delivered' }), { integration: { status: 'pending' } })[3]).toBe('Merge now (Studio)');
  });

  it('an accepted card waits for the deploy and is then done', () => {
    expect(way('6-completed', delivered({})).slice(4)).toEqual(['Accept done', 'Live now (With the next deploy)']);
    expect(way('6-completed', delivered({ state: 'live', since: '2026-12-28T13:52:00' })).slice(3))
      .toEqual(['Merge done', 'Accept done', 'Live done (28 Dec, 13:52)']);
  });

  it('leaves Live out for a document and for a project without deploys', () => {
    for (const figures of [delivered({ document: true, deploys: false }), delivered({ deploys: false })])
      expect(way('6-completed', figures)).toEqual(['Brief done', 'Build done', 'Review done', 'Merge done (28 Dec, 11:58)', 'Accept done']);
  });

  it('shows no tick for a merge that never happened', () => {
    expect(way('6-completed', emptyCardFigures())[3]).toBe('Merge open');
  });
});
