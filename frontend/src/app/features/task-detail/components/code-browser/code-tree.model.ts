import type { GitFileChange } from '../../../git';
import { fileMark, type FileMark } from './code-files.model';

/** One row of the file tree: a file, or folders joined into one row ("src/app/components"). */
export interface CodeTreeNode {
  readonly path: string;
  readonly label: string;
  readonly depth: number;
  readonly file: GitFileChange | null;
  readonly mark: FileMark | null;
  readonly children: readonly CodeTreeNode[];
}

interface Folder {
  readonly folders: Map<string, Folder>;
  readonly files: { name: string; file: GitFileChange }[];
}

/** Folders come before files, both in name order. A folder whose only entry is a folder joins it. */
export function buildCodeTree(files: readonly GitFileChange[]): CodeTreeNode[] {
  const root: Folder = { folders: new Map(), files: [] };
  for (const file of files) {
    const parts = file.path.split('/').filter(Boolean);
    const name = parts.pop();
    if (!name) continue;
    let folder = root;
    for (const part of parts) {
      let next = folder.folders.get(part);
      if (!next) folder.folders.set(part, next = { folders: new Map(), files: [] });
      folder = next;
    }
    folder.files.push({ name, file });
  }
  return nodesOf(root, '', 0);
}

function nodesOf(folder: Folder, parent: string, depth: number): CodeTreeNode[] {
  const byName = (a: string, b: string): number => a.localeCompare(b, 'en', { sensitivity: 'base' }) || (a < b ? -1 : 1);
  const folders = [...folder.folders].sort(([a], [b]) => byName(a, b)).map(([name, entry]): CodeTreeNode => {
    let label = name;
    let current = entry;
    while (!current.files.length && current.folders.size === 1) {
      const [[next, only]] = current.folders;
      label += `/${next}`;
      current = only;
    }
    const path = parent + label;
    return { path, label, depth, file: null, mark: null, children: nodesOf(current, `${path}/`, depth + 1) };
  });
  const files = [...folder.files].sort((a, b) => byName(a.name, b.name)).map(({ name, file }): CodeTreeNode => ({
    path: file.path, label: name, depth, file, mark: fileMark(file), children: [],
  }));
  return [...folders, ...files];
}

/** Rows a tree shows when the named folders are closed. */
export function visibleTreeRows(nodes: readonly CodeTreeNode[], closed: ReadonlySet<string>): CodeTreeNode[] {
  return nodes.flatMap(node => node.file || closed.has(node.path)
    ? [node] : [node, ...visibleTreeRows(node.children, closed)]);
}

/** The files in the order the tree shows them; "Previous file" and "Next file" follow it. */
export function filesInTreeOrder(nodes: readonly CodeTreeNode[]): string[] {
  return nodes.flatMap(node => node.file ? [node.path] : filesInTreeOrder(node.children));
}
