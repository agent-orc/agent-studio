/** AGT-5459: the topics of the project settings, in tab order; the key is the hub section and address suffix. */
export const PROJECT_SETTINGS_TOPICS = [
  { key: 'settings', label: 'Overview' },
  { key: 'settings/general', label: 'General' },
  { key: 'settings/repository', label: 'Repository' },
  { key: 'settings/agents', label: 'Agents and models' },
  { key: 'settings/execution', label: 'Execution and quota' },
  { key: 'settings/review', label: 'Review and integration' },
  { key: 'settings/deploy', label: 'Deploy and notifications' },
] as const;

export type ProjectSettingsTopic = typeof PROJECT_SETTINGS_TOPICS[number]['key'];

/**
 * The topic that holds the field of each setup or readiness hint. The settings
 * page marks the field with the same `data-setting-key`; list every new key here.
 */
export const PROJECT_SETTING_TOPICS = {
  'project-name': 'settings/general',
  'short-code': 'settings/general',
  'project-workspace': 'settings/general',
  'repository-url': 'settings/repository',
  'repository-path': 'settings/repository',
  'server-checkout': 'settings/repository',
  'repository-visibility': 'settings/repository',
  'integration-branch': 'settings/repository',
  'commit-co-author': 'settings/repository',
  'execution-runner': 'settings/execution',
  'verify-definition': 'settings/execution',
} as const satisfies Record<string, ProjectSettingsTopic>;

export type ProjectSettingKey = keyof typeof PROJECT_SETTING_TOPICS;

/** Topic of a setting key; a key this version does not know opens the overview. */
export function projectSettingTopic(key: string): ProjectSettingsTopic {
  return Object.hasOwn(PROJECT_SETTING_TOPICS, key) ? PROJECT_SETTING_TOPICS[key as ProjectSettingKey] : 'settings';
}
