import type {
  InstructionCatalogResponse,
  InstructionItem,
} from '../../../../../services/instruction-catalog.service';
import type { ProductStateEntry } from '../../../../../models/product-state.model';

const RELEASE = { id: 'r7', version: '2026.12.01.2', commitSha: 'e'.repeat(40), createdAtUtc: '2026-12-01T09:00:00Z',
  productVersion: '0.9.5', productTag: 'v0.9.5', commitsAfterTag: 0 };

/** AGT-4785 entry of a file whose latest revision runs on PROD since 1 December. */
export const LIVE_ON_PROD: ProductStateEntry = {
  subject: '.agents/skills/visual-design/SKILL.md', kind: 'file', state: 'live', release: RELEASE,
  changedAfterRelease: false, plannedNotDeployed: [],
  environments: [{ environmentId: 'production', name: 'PROD', kind: 'production', state: 'live', release: RELEASE,
    sinceUtc: '2026-12-01T10:00:00Z', planned: false }],
  lastChange: { sha: 'e'.repeat(40), atUtc: '2026-11-30T16:00:00Z' },
};

/** AGT-4785 entry of a file changed on develop on 5 December, after the release PROD runs. */
export const CHANGED_ON_DEVELOP: ProductStateEntry = {
  subject: 'prompts/runtime/code-review-step.md', kind: 'file', state: 'on-develop', release: RELEASE,
  changedAfterRelease: true, plannedNotDeployed: [],
  environments: [{ environmentId: 'production', name: 'PROD', kind: 'production', state: 'older', release: RELEASE,
    sinceUtc: '2026-12-01T10:00:00Z', planned: false }],
  lastChange: { sha: 'f'.repeat(40), atUtc: '2026-12-05T14:30:00Z' },
};

/** Instructions catalogue fixture for component specs (AGT-4787). */
export function instructionItem(id: string, patch: Partial<InstructionItem>): InstructionItem {
  return {
    id, type: 'prompt', name: id, title: id, description: '', group: '', path: id,
    owner: null, ownerTitle: null, ownerSource: null, revision: null, lastChange: null,
    reviewStatus: null, lastReviewedAt: null, reviewFindingCount: null, isOverride: false,
    overrideScope: null, overrideProject: null, overrideStep: null, overrideOf: null,
    overrideUpdatedAt: null, productState: null, ...patch,
  };
}

export const CATALOG: InstructionCatalogResponse = {
  items: [
    instructionItem('prompt:code-review-step.md', { owner: 'quality-lead', ownerTitle: 'Quality lead', ownerSource: 'prompt-companion',
      lastChange: { sha: 'a'.repeat(40), committedAt: '2026-10-01T10:00:00Z', subject: 'Tighten review', release: 'v0.9.5' } }),
    instructionItem('prompt-override:project:Alpha:aspect-code-quality', { owner: 'quality-lead', ownerTitle: 'Quality lead',
      ownerSource: 'inherited', isOverride: true, overrideScope: 'project', overrideProject: 'Alpha', overrideStep: 'aspect-code-quality', path: null }),
    instructionItem('prompt-override:project:Beta:aspect-code-quality', { isOverride: true, overrideScope: 'project',
      overrideProject: 'Beta', overrideStep: 'aspect-code-quality', path: null }),
    instructionItem('skill:.agents/skills/visual-design/SKILL.md', { type: 'skill', owner: 'design-lead', ownerTitle: 'Design lead', ownerSource: 'owner-map' }),
    instructionItem('agent-doc:AGENTS.md', { type: 'agent-doc', owner: 'chief-of-staff', ownerTitle: 'Chief of staff', ownerSource: 'owner-map' }),
    instructionItem('charter:quality-lead', { type: 'charter', owner: 'quality-lead', ownerTitle: 'Quality lead', ownerSource: 'type-default' }),
  ],
  owners: [
    { id: 'chief-of-staff', title: 'Chief of staff' },
    { id: 'design-lead', title: 'Design lead' },
    { id: 'quality-lead', title: 'Quality lead' },
  ],
  history: { state: 'ready', refreshedAt: '2026-12-08T10:00:00Z', reason: null, releasesKnown: true },
  productStates: null,
};
