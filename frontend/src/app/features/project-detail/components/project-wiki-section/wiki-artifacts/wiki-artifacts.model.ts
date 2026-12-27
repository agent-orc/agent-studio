import type { SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import type { ChatArtifactKind, ChatArtifactSummary, ChatArtifactVersion } from '../../../../../services/chat-artifacts.service';

export type ArtifactKindFilter = 'all' | ChatArtifactKind;

/** Owner filter value of the orchestrator, whose artifacts carry no member handle. */
const ORCHESTRATOR_OWNER = '@orchestrator';
export const ALL_OWNERS = '';

const ARTIFACT_KIND_LABELS: Readonly<Record<ChatArtifactKind, string>> = {
  prototype: 'Prototype',
  app: 'Work app',
  report: 'Report',
};

export const ARTIFACT_KIND_OPTIONS: readonly SegmentedOption<ArtifactKindFilter>[] = [
  { value: 'all', label: 'All', testid: 'wiki-artifacts-kind-all' },
  { value: 'prototype', label: 'Prototypes', testid: 'wiki-artifacts-kind-prototype' },
  { value: 'app', label: 'Work apps', testid: 'wiki-artifacts-kind-app' },
  { value: 'report', label: 'Reports', testid: 'wiki-artifacts-kind-report' },
];

/** Where a taken artifact would live in docs/, by kind; the person may change it. */
const DOCS_FOLDERS: Readonly<Record<ChatArtifactKind, string>> = {
  prototype: 'docs/prototypes/',
  app: 'docs/work-apps/',
  report: 'docs/reports/',
};

/** The label of a kind; an unknown kind from a newer server shows as stored. */
export function artifactKindLabel(kind: string): string {
  return (ARTIFACT_KIND_LABELS as Readonly<Record<string, string>>)[kind] ?? kind;
}

function ownerKey(owner: string | null): string {
  return owner ?? ORCHESTRATOR_OWNER;
}

export function ownerLabel(owner: string | null): string {
  return owner ?? 'Orchestrator';
}

/** The distinct owners of `items`, the orchestrator first, then by handle. */
export function artifactOwners(items: readonly ChatArtifactSummary[]): { value: string; label: string }[] {
  const owners = [...new Set(items.map(item => ownerKey(item.ownerMember)))];
  return owners
    .sort((left, right) => (left === ORCHESTRATOR_OWNER ? -1 : right === ORCHESTRATOR_OWNER ? 1 : left.localeCompare(right)))
    .map(value => ({ value, label: value === ORCHESTRATOR_OWNER ? 'Orchestrator' : value }));
}

/** Narrows the list by kind, owner and a case-insensitive name search; keeps the server order. */
export function filterArtifacts(
  items: readonly ChatArtifactSummary[],
  filter: { kind: ArtifactKindFilter; owner: string; query: string },
): ChatArtifactSummary[] {
  const query = filter.query.trim().toLowerCase();
  return items.filter(item =>
    (filter.kind === 'all' || item.kind === filter.kind)
    && (filter.owner === ALL_OWNERS || ownerKey(item.ownerMember) === filter.owner)
    && (!query || item.name.toLowerCase().includes(query)));
}

/** The repository path of a version's entry file, which a work app names in its references. */
export function artifactEntryPath(version: ChatArtifactVersion): string {
  return `${version.path}/index.html`;
}

export interface TakeIntoDocsProposal {
  name: string;
  version: number;
  kind: ChatArtifactKind;
  artifactPath: string;
  targetFolder: string;
}

export function takeIntoDocsProposal(version: ChatArtifactVersion): TakeIntoDocsProposal {
  return {
    name: version.name,
    version: version.version,
    kind: version.kind,
    artifactPath: artifactEntryPath(version),
    targetFolder: (DOCS_FOLDERS as Readonly<Record<string, string>>)[version.kind] ?? 'docs/',
  };
}

/** Normalizes the target folder the person typed to `docs/<...>/`; null when it leaves docs/. */
export function normalizeDocsFolder(value: string): string | null {
  const folder = value.trim().replace(/\\/g, '/').replace(/^\/+/, '').replace(/\/*$/, '/');
  if (folder !== 'docs/' && !folder.startsWith('docs/')) return null;
  if (folder.split('/').some(segment => segment === '..' || segment === '.')) return null;
  return folder;
}

export function takeIntoDocsTitle(proposal: TakeIntoDocsProposal): string {
  return `Take ${proposal.name} v${proposal.version} into docs`;
}

/**
 * The `card.create` arguments of a confirmed proposal (CH-7 directive route):
 * a Backlog card whose prompt names the artifact path, version and target folder.
 */
export function takeIntoDocsCardArgs(proposal: TakeIntoDocsProposal): Record<string, unknown> {
  const kind = artifactKindLabel(proposal.kind);
  return {
    title: takeIntoDocsTitle(proposal),
    lane: '0-backlog',
    prompt: [
      `Take the ${kind.toLowerCase()} artifact "${proposal.name}" version ${proposal.version} from the project's Studio data repository into the product documentation.`,
      '',
      `- Artifact path: ${proposal.artifactPath}`,
      `- Version: v${proposal.version}`,
      `- Target folder: ${proposal.targetFolder}`,
      '',
      'Copy the HTML of this version into the target folder, add its Wiki sidecar `<file>.meta.json` with kind and owner, and link it from the folder overview. Leave the artifact itself unchanged; new artifact versions come only from the chat.',
    ].join('\n'),
  };
}
