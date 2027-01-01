import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { RegistryProjectSummary } from '../../../../models/task.model';
import { projectRepositoryUrl } from '../../../../models/project-basics.model';

/** Where the code of a new project comes from. */
export type RepositoryChoice = 'url' | 'create' | 'folder';

/** Mirrors backend `GitHubAppReachableRepositories` (AGT-5514). */
export interface ReachableRepositories {
  connected: boolean;
  repositories: { name: string; cloneUrl: string; private: boolean; defaultBranch: string | null }[];
  /** Why the list may be incomplete. */
  problem: string | null;
}

export interface RepositoryOption {
  name: string;
  cloneUrl: string;
  private: boolean;
  defaultBranch: string | null;
  /** The project that already uses this repository. */
  projectName: string | null;
}

/** One key for the spellings of one HTTP clone URL: host and path without `.git`, credentials or letter case. */
export function repositoryKey(url: string): string {
  return url.trim().toLowerCase().replace(/^[a-z+]+:\/\//, '').replace(/^[^/@]*@/, '').replace(/\/+$/, '').replace(/\.git$/, '');
}

export function repositoryOptions(reachable: ReachableRepositories, projects: readonly RegistryProjectSummary[]): RepositoryOption[] {
  const owners = new Map(projects.map(project => [repositoryKey(projectRepositoryUrl(project)), project.displayName]));
  return reachable.repositories
    .map(repository => ({ ...repository, projectName: owners.get(repositoryKey(repository.cloneUrl)) ?? null }))
    .sort((a, b) => a.name.localeCompare(b.name, 'en'));
}

/** The repository a typed name or URL stands for. */
export function findRepository(options: readonly RepositoryOption[], text: string): RepositoryOption | null {
  const value = text.trim().toLowerCase();
  if (!value) return null;
  return options.find(option => option.name.toLowerCase() === value || repositoryKey(option.cloneUrl) === repositoryKey(value)) ?? null;
}

/** Every word has to occur in the name. A picked repository shows the whole list again. */
export function searchRepositories(options: readonly RepositoryOption[], text: string): readonly RepositoryOption[] {
  if (findRepository(options, text)) return options;
  const words = text.toLowerCase().split(/\s+/).filter(Boolean);
  return options.filter(option => words.every(word => option.name.toLowerCase().includes(word)));
}

/**
 * The execution location most projects of the workspace use, else most projects of the
 * installation, else the local host, else the first runner that accepts coding work.
 */
export function defaultExecutionLocation(facts: {
  available: readonly string[];
  workspaceProjects: readonly string[];
  settings: Readonly<Record<string, { executionLocation?: string | null }>>;
}): string {
  const mostUsed = (names: readonly string[]) => {
    const counts = new Map<string, number>();
    for (const name of names) {
      const location = facts.settings[name]?.executionLocation;
      if (location && facts.available.includes(location)) counts.set(location, (counts.get(location) ?? 0) + 1);
    }
    return [...counts].sort((a, b) => b[1] - a[1])[0]?.[0];
  };
  return mostUsed(facts.workspaceProjects) ?? mostUsed(Object.keys(facts.settings))
    ?? (facts.available.includes('local') ? 'local' : facts.available[0] ?? '');
}

/** The rules of `git check-ref-format --branch` a typing mistake can break. */
export function isBranchName(value: string): boolean {
  return !/[\s~^:?*[\\]|\.\.|\/\/|@\{|^[-/.]|[/.]$|\.lock$/.test(value);
}

export type OnboardStepState = 'waiting' | 'running' | 'done' | 'failed';
export type OnboardStepKey = 'project' | 'repository' | 'runner' | 'team';

export interface OnboardStep {
  key: OnboardStepKey;
  label: string;
  state: OnboardStepState;
  detail: string;
  /** The one action a failed step offers. */
  action: string | null;
}

export const ONBOARD_STEP_PRESENTATION: Record<OnboardStepState, { label: string; tone: StatusTone }> = {
  waiting: { label: 'Waiting', tone: 'neutral' },
  running: { label: 'Running', tone: 'running' },
  done: { label: 'Done', tone: 'success' },
  failed: { label: 'Failed', tone: 'danger' },
};
