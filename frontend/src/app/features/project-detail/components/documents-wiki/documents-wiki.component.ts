import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { catchError, from, map, mergeMap, of, toArray } from 'rxjs';
import { studioProjectSlug } from '../../../../core/navigation/studio-project-slug.util';
import type { WikiTreeNode } from '../../../../models/project-docs.model';
import { ProjectDocsService } from '../../../../services/project-docs.service';
import { buildWikiRouteHash } from '../project-wiki-section/wiki-deep-link';

@Component({
  selector: 'app-documents-wiki',
  imports: [LoadingSurfaceComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './documents-wiki.component.html',
  styleUrl: './documents-wiki.component.scss',
})
export class DocumentsWikiComponent {
  readonly projects = input.required<readonly string[]>();
  readonly query = signal('');
  private readonly docs = inject(ProjectDocsService);

  readonly catalogues = rxResource({
    params: () => [...new Set(this.projects())],
    stream: ({ params }) => from(params).pipe(
      mergeMap(project => this.docs.getWikiTree(project).pipe(
        map(tree => ({ project, rows: tree.exists ? folderRows(project, tree.root) : [], failed: !!tree.source?.error })),
        catchError(() => of({ project, rows: [], failed: true })),
      ), 4),
      toArray(),
    ),
  });

  readonly failures = computed(() => (this.catalogues.value() ?? []).filter(entry => entry.failed)
    .map(entry => entry.project).sort());
  readonly rows = computed(() => {
    const query = this.query().trim().toLowerCase();
    return (this.catalogues.value() ?? []).flatMap(entry => entry.rows)
      .filter(row => `${row.project} ${row.path}`.toLowerCase().includes(query))
      .sort((left, right) => left.project.localeCompare(right.project) || left.path.localeCompare(right.path));
  });
}

function folderRows(project: string, root: readonly WikiTreeNode[]) {
  const slug = studioProjectSlug(project);
  const folders = root.filter(node => node.type === 'folder' && node.relPath);
  const files = root.filter(node => node.type !== 'folder');
  const rows = folders.map(folder => ({
    ...summarize(folder.children),
    project,
    path: `docs/${folder.relPath}/`,
    href: buildWikiRouteHash(slug, { kind: 'folder', relPath: folder.relPath! }),
  }));
  if (files.length) {
    rows.unshift({ ...summarize(files), project, path: 'docs/', href: buildWikiRouteHash(slug, { kind: 'overview' }) });
  }
  return rows;
}

function summarize(nodes: readonly WikiTreeNode[]) {
  let files = 0;
  let graded = 0;
  let drift = 0;
  for (const node of nodes) {
    if (node.type === 'folder') {
      const nested = summarize(node.children);
      files += nested.files;
      graded += nested.graded;
      drift += nested.drift;
    } else {
      files++;
      if (typeof node.metadata?.hasDrift === 'boolean') graded++;
      if (node.metadata?.hasDrift) drift++;
    }
  }
  return { files, graded, drift };
}
