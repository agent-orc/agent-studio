export interface ProjectRegistryEntry {
  id: string;
  displayName: string;
  shortCode: string | null;
  workspaceId: string;
  archived: boolean;
  storageLocation?: string;
  repositoryUrl?: string | null;
  repositoryPath?: string | null;
}

/** The standalone authority uses resource names; the local registry uses UI names. */
export interface TaskServerProjectRegistryEntry {
  projectId: string;
  workspaceId: string;
  name: string;
  taskKeyPrefix: string;
}

export type ProjectRegistryRead = ProjectRegistryEntry | TaskServerProjectRegistryEntry;

export function projectRegistryIdentity(entry: TaskServerProjectRegistryEntry) {
  return { id: entry.projectId, workspaceId: entry.workspaceId, displayName: entry.name,
    shortCode: entry.taskKeyPrefix, archived: false };
}

export function normalizeProjectRegistryEntries(entries: readonly ProjectRegistryRead[]): ProjectRegistryEntry[] {
  return entries.map(entry => 'projectId' in entry
    ? projectRegistryIdentity(entry)
    : entry);
}

export function credentialFreeRepositoryUrl(value: string): boolean {
  const trimmed = value.trim();
  if (/^git@[A-Za-z0-9.-]+:[A-Za-z0-9._/-]+$/.test(trimmed)
      && !trimmed.includes('..')) return true;
  try {
    const url = new URL(trimmed);
    const localGit = url.protocol === 'git:' && ['localhost', '127.0.0.1', '[::1]'].includes(url.hostname);
    return (localGit || ['https:', 'ssh:'].includes(url.protocol))
      && !!url.hostname && !!url.pathname.replaceAll('/', '')
      && (url.protocol !== 'ssh:' ? !url.username : !url.username || url.username === 'git')
      && !url.password && !url.search && !url.hash;
  } catch { return false; }
}
