import { describe, expect, it } from 'vitest';
import { teamMemberReasonLabel } from './team-member-reasons';

describe('teamMemberReasonLabel', () => {
  it.each(['member-not-running', 'member-version-changed', 'no-project-in-scope', 'investigation-not-allowed',
    'goal-not-open', 'goal-lead-changed', 'goal-not-readable', 'member-not-onboarded', 'no-model-route',
    'card-planning-not-supported', 'fleet-diagnosis-not-supported', 'design-walk-not-supported',
    'design-walk-material-missing', 'runner-lease-unclaimed'])('gives %s a sentence', code => {
    expect(teamMemberReasonLabel(code)).toMatch(/^[A-Z].*\.$/);
  });
  it('names the missing model route and passes unknown codes through', () => {
    expect(teamMemberReasonLabel('no-model-route')).toBe('The host offers no model that this member may use.');
    expect(teamMemberReasonLabel('grant-not-live')).toBe('grant-not-live');
  });
});
