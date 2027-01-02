import type { GitFileChange } from '../../../git';

/** The parts of a product a changed file can belong to, in the order the filter shows them. */
export const CODE_AREAS = ['interface', 'server', 'tests', 'documents', 'other'] as const;
export type CodeArea = typeof CODE_AREAS[number];

export const CODE_AREA_LABELS: Readonly<Record<CodeArea, string>> = {
  interface: 'Interface',
  server: 'Server',
  tests: 'Tests',
  documents: 'Documents',
  other: 'Other',
};

const TEST_PATH = /(^|\/)(e2e|tests?|__tests__|specs?)\/|\.(spec|test)\.[^/]+$|(^|\/)[^/]*\.?Tests?\/|Tests?\.(cs|java|kt)$|(^|\/)test_[^/]+\.py$/;
const DOCUMENT_PATH = /(^|\/)docs?\/|\.(md|markdown|txt|rst|adoc)$/i;
const INTERFACE_PATH = /(^|\/)(frontend|web|ui|client)\/|\.(html?|s?css|less|tsx|jsx|vue|svelte)$/i;
const SERVER_PATH = /\.(cs|csproj|java|kt|go|rs|py|rb|php|sql|fs|ts|js|mjs)$/i;
const SOURCE_FILE = /\.(cs|fs|java|kt|go|rs|py|rb|php|sql|tsx?|jsx?|mjs|cjs|vue|svelte|html?|s?css|less|sh|c|h|cc|cpp|hpp|swift)$/i;
const GENERATED_FILE = /(^|\/)(package-lock\.json|yarn\.lock|pnpm-lock\.yaml|packages\.lock\.json)$|\.(g|generated|designer)\.[^/]+$|\.min\.(js|css)$|\.snap$|(^|\/)(dist|generated|node_modules)\//i;

/** The area of one file, from its path alone. Tests win over the folder they stand in. */
export function codeAreaOf(path: string): CodeArea {
  if (TEST_PATH.test(path)) return 'tests';
  if (DOCUMENT_PATH.test(path)) return 'documents';
  if (INTERFACE_PATH.test(path)) return 'interface';
  return SERVER_PATH.test(path) ? 'server' : 'other';
}

/**
 * The file the tab opens first: the changed source file with the most added
 * lines. Other files, tests, documents and generated files follow in this
 * order; equal counts are decided by the path.
 */
export function firstFileToOpen(files: readonly GitFileChange[]): string | null {
  const first = [...files].sort((a, b) => openingRank(a) - openingRank(b)
    || b.added - a.added
    || (a.path < b.path ? -1 : a.path > b.path ? 1 : 0))[0];
  return first?.path ?? null;
}

function openingRank(file: GitFileChange): number {
  if (GENERATED_FILE.test(file.path)) return 5;
  if (fileMark(file) === 'deleted') return 4;
  const area = codeAreaOf(file.path);
  if (area === 'documents') return 3;
  if (area === 'tests') return 2;
  return SOURCE_FILE.test(file.path) ? 0 : 1;
}

export type FileMark = 'new' | 'deleted' | 'moved';

/** The word beside a file that is more than edited, or null. */
export function fileMark(file: Pick<GitFileChange, 'status'>): FileMark | null {
  switch (file.status.trim()[0]) {
    case 'A':
    case '?': return 'new';
    case 'D': return 'deleted';
    case 'R': return 'moved';
    default: return null;
  }
}

export function baseName(path: string): string {
  return path.slice(path.lastIndexOf('/') + 1);
}

/** The folder of a file, or an empty text for a file at the top. */
export function folderOf(path: string): string {
  const slash = path.lastIndexOf('/');
  return slash < 0 ? '' : path.slice(0, slash);
}

/** The files the search and the area choice leave. Every word of the query must occur in the path. */
export function filterFiles(files: readonly GitFileChange[], query: string, area: CodeArea | null): GitFileChange[] {
  const words = query.toLowerCase().split(/\s+/).filter(Boolean);
  return files.filter(file => {
    const path = file.path.toLowerCase();
    return (!area || codeAreaOf(file.path) === area) && words.every(word => path.includes(word));
  });
}

export function areaCounts(files: readonly GitFileChange[]): Record<CodeArea, number> {
  const counts: Record<CodeArea, number> = { interface: 0, server: 0, tests: 0, documents: 0, other: 0 };
  for (const file of files) counts[codeAreaOf(file.path)]++;
  return counts;
}

/** Classifies a path for the rendered preview. */
export function previewKindOf(path: string | null | undefined): 'markdown' | 'html' | null {
  const extension = path?.split(/[?#]/)[0].match(/\.([^./]+)$/)?.[1].toLowerCase();
  if (extension === 'md' || extension === 'markdown') return 'markdown';
  return extension === 'html' || extension === 'htm' ? 'html' : null;
}
