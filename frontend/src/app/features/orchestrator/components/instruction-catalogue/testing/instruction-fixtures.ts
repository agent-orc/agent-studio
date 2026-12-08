import type {
  InstructionCatalogResponse,
  InstructionItem,
} from '../../../../../services/instruction-catalog.service';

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
};
