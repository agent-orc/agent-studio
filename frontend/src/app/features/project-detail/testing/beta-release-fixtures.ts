import type { BetaReleaseView } from '../state/beta-release.model';

/** A ready Beta version as the Owner sees it. */
export function betaReleaseFixture(change: Partial<BetaReleaseView> = {}): BetaReleaseView {
  return {
    betaName: 'Staging', masterName: 'Production', releaseId: 'rel-2', version: '2026.10.19.2',
    commit: 'c2d3e4f5a6b7c8d9e0f1a2b3c4d5e6f708192a3b', state: 'ready', missing: [], held: false,
    releaseBy: 'owner', note: null, decision: null, canRelease: true, canHold: true, ...change,
  };
}

/** The same version while its evidence does not allow Master. */
export function betaNotReadyFixture(change: Partial<BetaReleaseView> = {}): BetaReleaseView {
  return betaReleaseFixture({
    state: 'not-ready', canRelease: false,
    missing: [
      { code: 'red-check', text: 'A full check of this commit is red: batch gate.' },
      { code: 'unfinished-check', text: 'A full check of this commit is still running: post-merge run.' },
      { code: 'no-green-check', text: 'No full check of this commit is green.' },
    ],
    ...change,
  });
}
