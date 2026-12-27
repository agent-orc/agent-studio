import { execFileSync } from 'node:child_process';
import { join } from 'node:path';

/**
 * Gives the prebuilt test server's checkout an `origin` for specs that need
 * published refs. The checkout has no remote (AGT-5444), so the origin is a
 * bare repository inside the disposable workspace, never the host's remote.
 * It publishes the copy's `develop` and `main`; its default branch is `main`
 * when that branch exists.
 */
export function addCheckoutOrigin(workspace: string, checkout: string): void {
  const git = (...args: string[]) => execFileSync('git', args, { encoding: 'utf8' }).trim();
  const origin = join(workspace, 'checkout-origin.git');
  const branches = git('-C', checkout, 'for-each-ref', '--format=%(refname:short)', 'refs/heads/develop', 'refs/heads/main').split('\n').filter(Boolean);
  if (branches.length === 0) throw new Error(`${checkout} has neither a develop nor a main branch to publish.`);
  git('clone', '--quiet', '--bare', '--shared', checkout, origin);
  git('--git-dir', origin, 'symbolic-ref', 'HEAD', `refs/heads/${branches.includes('main') ? 'main' : 'develop'}`);
  git('-C', checkout, 'remote', 'add', 'origin', origin);
  git('-C', checkout, 'fetch', '--quiet', 'origin', ...branches.map(branch => `+refs/heads/${branch}:refs/remotes/origin/${branch}`));
  git('-C', checkout, 'remote', 'set-head', 'origin', '--auto');
}
