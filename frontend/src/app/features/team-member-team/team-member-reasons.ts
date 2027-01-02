/** One plain sentence for each reason code a session, report or log entry of a team member can carry. */
const REASONS: Partial<Record<string, string>> = {
  'workspace-quota-warning': 'Workspace quota warning',
  'runner-lease-unclaimed': 'No host took this session within 30 minutes.',
  'member-not-running': 'This member is neither active nor in shadow.',
  'member-version-changed': 'The member has a newer version than this session.',
  'no-project-in-scope': 'No project is left in the scope of this member.',
  'investigation-not-allowed': 'This member may not investigate.',
  'goal-not-open': 'The goal is gone, paused or finished.',
  'goal-lead-changed': 'The goal has a new lead.',
  'goal-not-readable': 'The goal could not be read.',
  'member-not-onboarded': 'The hiring of this member is not finished.',
  'no-model-route': 'The host offers no model that this member may use.',
  'card-planning-not-supported': 'The host cannot plan cards.',
  'fleet-diagnosis-not-supported': 'The host cannot run fleet diagnoses.',
  'design-walk-not-supported': 'The host cannot run a design walk, or the member lacks the right.',
  'response-schema-invalid': 'The answer had the wrong format.',
  'design-walk-material-missing': 'Pictures or the prompt of the design walk are missing.',
};

export function teamMemberReasonLabel(reason: string): string {
  return REASONS[reason] ?? reason;
}
