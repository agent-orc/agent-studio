/** `asked` waits for the release manager; `owner` means the release manager gave no answer. */
export interface BetaReleaseDecision {
  id: string;
  status: 'asked' | 'release' | 'wait' | 'owner';
  reason: string | null;
  decidedBy: string | null;
  atUtc: string;
}

/** `GET /api/projects/{project}/deploy/beta-release` (AGT-5572). */
export interface BetaReleaseView {
  betaName: string;
  masterName: string;
  releaseId: string | null;
  version: string | null;
  commit: string | null;
  state: 'ready' | 'not-ready' | 'releasing' | 'in-master';
  /** The conditions the Beta version does not meet yet; `text` is a full sentence. */
  missing: { code: string; text: string }[];
  held: boolean;
  releaseBy: 'owner' | 'release-manager';
  note: string | null;
  decision: BetaReleaseDecision | null;
  canRelease: boolean;
  canHold: boolean;
}

export function isBetaReleaseView(value: unknown): value is BetaReleaseView {
  return !!value && typeof value === 'object' && !Array.isArray(value)
    && typeof (value as { betaName?: unknown }).betaName === 'string'
    && Array.isArray((value as { missing?: unknown }).missing);
}
