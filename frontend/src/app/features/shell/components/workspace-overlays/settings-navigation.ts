export const SECTION_LABELS = {
  overview: 'Overview',
  standards: 'Standards',
  changes: 'Changes',
  models: 'Models and CLIs',
  caps: 'CLI Management',
  'codex-runs': 'Codex runs per sign-in',
  guardrails: 'Quota and Guardrails (G4)',
  tokens: 'Token usage',
  orchestrator: 'Orchestrator',
  operations: 'Operations',
  screenshots: 'Visual evidence',
  notifications: 'Notifications',
  credentials: 'Credentials',
  secrets: 'Secrets',
  github: 'GitHub',
  gemini: 'Google Gemini',
  'remote-hosts': 'Environment',
  'task-server': 'Task Server',
  workspaces: 'Workspaces',
  retention: 'Retention',
  appearance: 'Appearance',
  updates: 'Updates',
} as const;

export const SETTINGS_GROUPS = [
  { id: 'projects', label: 'All projects', sections: ['overview', 'standards', 'changes'] },
  { id: 'workspace', label: 'Workspace', sections: [
    'models', 'caps', 'guardrails', 'tokens', 'orchestrator', 'operations', 'screenshots',
    'notifications', 'credentials', 'secrets', 'github', 'gemini', 'remote-hosts', 'task-server',
    'workspaces', 'retention', 'appearance', 'updates',
  ] },
] as const satisfies readonly {
  id: string;
  label: string;
  sections: readonly (keyof typeof SECTION_LABELS)[];
}[];
