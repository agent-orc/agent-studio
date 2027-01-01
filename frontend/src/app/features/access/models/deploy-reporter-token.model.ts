/**
 * Deploy reporter tokens (AGT-3879, AGT-5137): a credential for the deploy
 * chain or studio-quick. The Owner lists, issues and revokes them at
 * `/api/instance/deploy/reporter-tokens`; the secret is returned once.
 */

export const DEPLOY_REPORTER_TOKENS_PATH = '/api/instance/deploy/reporter-tokens';
/** The server refuses a longer name (`invalid-name`). */
export const DEPLOY_REPORTER_TOKEN_NAME_MAX = 80;

export const REPORTER_TOKEN_USES = [
  { scope: 'deploy.report', label: 'Report deploys', hint: 'The deploy chain reports the steps of a deploy to Studio.' },
  { scope: 'quick', label: 'Put quick changes live', hint: 'On the Studio host, studio-quick puts quick changes live on Master.' },
] as const;

export type ReporterTokenScope = typeof REPORTER_TOKEN_USES[number]['scope'];

/** `DeployReporterTokenResponse`. */
export interface DeployReporterToken {
  id: string;
  name: string;
  scopes: readonly string[];
  createdAt: string;
  /** The user id of the Owner who issued it. */
  createdBy: string | null;
  expiresAt: string | null;
  lastUsedAt: string | null;
  revokedAt: string | null;
}

/** `DeployReporterTokenCreatedResponse`: the token and its secret, shown once. */
export interface CreatedDeployReporterToken {
  token: DeployReporterToken;
  secret: string;
}

/** The tokens the section lists: revoked ones are gone, the newest comes first. */
export function listedReporterTokens(tokens: readonly DeployReporterToken[]): DeployReporterToken[] {
  return tokens
    .filter(token => !token.revokedAt)
    .sort((a, b) => Date.parse(b.createdAt) - Date.parse(a.createdAt));
}

/** A `yyyy-mm-dd` date input as the end of that day in UTC, or null for no expiry. */
export function reporterTokenExpiry(date: string): string | null {
  if (!/^\d{4}-\d{2}-\d{2}$/.test(date)) return null;
  const end = new Date(`${date}T23:59:59.000Z`);
  return Number.isNaN(end.getTime()) ? null : end.toISOString();
}
