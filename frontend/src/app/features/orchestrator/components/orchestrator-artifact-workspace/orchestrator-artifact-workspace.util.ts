import { type Observable, catchError, forkJoin, map, of, switchMap } from 'rxjs';
import type { ArtifactElementRef, ChatArtifact } from 'coding-agent-chat/core';
import type {
  ChatArtifactsService, ChatArtifactSummary, ChatArtifactVersion,
} from '../../../../services/chat-artifacts.service';

/** Artifacts the panel lists, newest first; each costs one versions request per refresh. */
export const ARTIFACT_PANEL_MAX_ARTIFACTS = 24;

/**
 * The panel's view of one stored artifact: the name is its id, `v<N>` the id
 * and label of a version, versions oldest first. A team member's artifact
 * names the member, the orchestrator's names the Orchestrator.
 */
export function toChatArtifact(summary: ChatArtifactSummary, versions: readonly ChatArtifactVersion[]): ChatArtifact {
  const owner = summary.ownerMember;
  return {
    id: summary.name,
    name: summary.name,
    kind: summary.kind,
    owner: owner
      ? { id: owner, name: owner, handle: owner.replace(/^@/, ''), kind: 'agent' }
      : { id: 'orchestrator', name: 'Orchestrator', kind: 'agent' },
    versions: [...versions]
      .sort((left, right) => left.version - right.version)
      .map(item => ({ id: `v${item.version}`, label: `v${item.version}`, createdAt: item.createdAt })),
  };
}

/** The stored version number of a panel version id `v<N>`, or null for any other id. */
export function artifactVersionNumber(id: string): number | null {
  const match = /^v([1-9]\d{0,8})$/.exec(id);
  return match ? Number(match[1]) : null;
}

/**
 * The label of a click comment. It names the element, its `data-ref` and the
 * artifact version, so the composer line `Comment on <label>: ` tells the chat
 * which artifact to change: `Start [timer-start] in pomodoro/v1`.
 */
export function artifactCommentLabel(element: Pick<ArtifactElementRef, 'label' | 'dataRef'>, name: string,
  versionId: string): string {
  const text = clip(element.label, 40);
  const dataRef = element.dataRef && element.dataRef !== element.label ? ` [${clip(element.dataRef, 24)}]` : '';
  return `${text}${dataRef} in ${name}/${versionId}`;
}

/**
 * Read the project's artifacts and the versions of the newest
 * {@link ARTIFACT_PANEL_MAX_ARTIFACTS}. An artifact whose versions cannot be
 * read (for example removed meanwhile) is left out; a failed list fails.
 */
export function loadChatArtifacts(service: ChatArtifactsService, project: string): Observable<ChatArtifact[]> {
  return service.list(project).pipe(
    switchMap(list => {
      const summaries = list.items.slice(0, ARTIFACT_PANEL_MAX_ARTIFACTS);
      if (!summaries.length) return of([]);
      return forkJoin(summaries.map(summary => service.versions(project, summary.name).pipe(
        map(versions => versions.items.length ? toChatArtifact(summary, versions.items) : null),
        catchError(() => of(null)),
      )));
    }),
    map(items => items.filter((item): item is ChatArtifact => item !== null)),
  );
}

function clip(text: string, max: number): string {
  const clean = text.replace(/\s+/g, ' ').trim();
  return clean.length > max ? `${clean.slice(0, max - 1).trimEnd()}…` : clean;
}
