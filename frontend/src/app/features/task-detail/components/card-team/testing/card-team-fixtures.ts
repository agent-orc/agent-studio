import type { CardCondition, CardReviewAspect, CardReviewRound, CardStatement, CardTeamView } from '../../../../../models/card-team.model';

const at = (time: string) => `2026-12-28T${time}:00Z`;

function condition(number: number, text: string, overrides: Partial<CardCondition> = {}): CardCondition {
  return { number, text, state: 'proven', proof: null, kind: null, reference: null, reason: null, check: null, ...overrides };
}

/** The condition that the last review left open in part. */
export const OPEN_CONDITION = condition(3, 'A restart during a review keeps the lease too.', {
  state: 'partly', proof: 'The test covers a restart during a build, not during a review.', kind: 'test',
  reference: 'backend.Tests/LeaseTests.cs::Restart_keeps_the_lease',
});
const CHECK = { by: 'Sam', at: at('12:10'), reason: 'Seen on the test host: the review went on after the restart.' };

function aspect(topic: CardReviewAspect['topic'], name: string, state: CardReviewAspect['state'], summary: string, carriedOver = false): CardReviewAspect {
  return { topic, aspect: name, state, summary, carriedOver };
}

export function reviewRound(number: number, overrides: Partial<CardReviewRound> = {}): CardReviewRound {
  return {
    number, attemptId: `rev_${number}`, result: 'passed', finishedAt: at(`${String(6 + number).padStart(2, '0')}:33`), machine: 'build-host-1', summary: null,
    aspects: [aspect('requirements', 'requirement-fit', 'passed', 'Everything the brief asks for is built.'),
      aspect('code', 'code-quality', 'passed', 'The change is small and reuses the lease store.')], ...overrides,
  };
}

function statement(roleId: string, role: string, name: string, headline: string, text: string, overrides: Partial<CardStatement> = {}): CardStatement {
  return { roleId, role, memberId: name.toLowerCase(), name, portraitUrl: null, state: 'fits', objections: 0, headline, text,
    source: { label: 'Review round 3, Requirements and Look', at: at('11:20') }, revision: `${roleId}-1`, ...overrides };
}

/** A reviewed card: three statements fit, the quality lead has an objection, four conditions with one proven in part. */
export function cardTeam(overrides: Partial<CardTeamView> = {}): CardTeamView {
  return {
    revision: 'team-1',
    statements: [
      statement('quality-lead', 'Quality lead', 'Quinn', 'One acceptance condition is not proven.',
        'A restart during a review keeps the lease too.\nThe test covers a restart during a build, not during a review.', { state: 'objection', objections: 1 }),
      statement('review-lead', 'Review lead', 'Riley', 'The code and its documentation are in order.',
        'Code: The change is small and reuses the lease store.\nDocumentation: The runner guide names the new time limit.',
        { source: { label: 'Acceptance verdict', at: at('11:40') } }),
      statement('release-manager', 'Release manager', 'Remy', 'The change is on develop.', 'Two merges stopped before the last one passed.',
        { source: { label: 'Delivery of the card', at: at('11:58') } }),
      statement('cost-controller', 'Cost controller', 'Cora', 'The card cost $11.82, close to the usual $9.40.',
        'The median of the finished cards of this project in the last 30 days is $9.40.', { source: { label: 'Cost of the card', at: null } }),
    ],
    recommendation: { memberId: 'riley', name: 'Riley', choice: 'accept', at: at('11:40') },
    conditions: {
      recorded: true, attemptId: 'rev_3', round: 3, at: at('11:20'),
      items: [
        condition(1, 'The runner keeps its lease when the host restarts.', { proof: 'The test restarts the host and reads the same lease.',
          kind: 'test', reference: 'backend.Tests/LeaseTests.cs::Host_restart_keeps_the_lease' }),
        condition(2, 'The page names the host that holds the lease.', { proof: 'The picture shows the host beside the lease.',
          kind: 'picture', reference: 'results/lease-page.png' }),
        OPEN_CONDITION,
        condition(4, 'The guide names the time limit.', { proof: 'The chapter names 90 seconds.', kind: 'file', reference: 'docs/operations/runner.md' }),
      ],
    },
    rounds: [
      reviewRound(1, { result: 'failed', aspects: [aspect('requirements', 'requirement-fit', 'failed', 'The lease is lost when the host restarts.'),
        aspect('code', 'code-quality', 'passed', 'The change is small.')] }),
      reviewRound(2, { result: 'remarks', aspects: [aspect('requirements', 'requirement-fit', 'passed', 'The lease survives a restart.'),
        aspect('code', 'code-quality', 'remarks', 'The time limit is written in two places.'),
        aspect('documentation', 'documentation-impact', 'remarks', 'The runner guide does not name the time limit.')] }),
      reviewRound(3, { result: 'remarks', finishedAt: at('11:20'), summary: 'One condition needs a second look.', aspects: [
        aspect('requirements', 'requirement-fit', 'remarks', 'Three of four conditions are proven. The restart during a review has no test.'),
        aspect('code', 'code-quality', 'passed', 'The change is small and reuses the lease store.'),
        aspect('documentation', 'documentation-impact', 'passed', 'The runner guide names the new time limit.', true),
        aspect('tests', 'tests-and-evidence', 'passed', 'The new tests fail without the change.'),
        aspect('look', 'visual-review', 'passed', 'The page fits at 390 and 1440 px.')] }),
    ],
    mayCheck: true, ...overrides,
  };
}

/** The same card after a person answered the objection. */
export function resolvedCardTeam(): CardTeamView {
  const team = cardTeam({ revision: 'team-2' });
  const [quality, ...others] = team.statements;
  return { ...team,
    statements: [{ ...quality, state: 'fits', objections: 0, headline: 'Every acceptance condition is proven or was checked again.', revision: 'quality-lead-2' }, ...others],
    conditions: { ...team.conditions, items: team.conditions.items.map(item => item === OPEN_CONDITION ? { ...item, check: CHECK } : item) } };
}

/** An old card: it has a review from the time before the conditions were recorded. */
export function oldCardTeam(): CardTeamView {
  const team = cardTeam();
  return { ...team, revision: 'team-old', mayCheck: false, conditions: { recorded: false, attemptId: null, round: null, at: null,
    items: team.conditions.items.map(({ number, text }) => condition(number, text, { state: null })) } };
}

/** A card before its first review. */
export function unreviewedCardTeam(): CardTeamView {
  const old = oldCardTeam();
  return { ...old, revision: 'team-0', rounds: [], recommendation: null, statements: old.statements.map(item => ({ ...item, state: 'waits', objections: 0,
    headline: 'Waits for the first review.', text: 'Waits for the first review.', source: { label: 'No review yet', at: null } })) };
}
