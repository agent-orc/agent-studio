import type { DeployReporterToken } from '../models/deploy-reporter-token.model';

/** Built at runtime so no token-shaped literal lands in source. */
export const REPORTER_SECRET = ['dpr', 'rpt_new', Math.random().toString(36).slice(2)].join('.');

export function reporterToken(overrides: Partial<DeployReporterToken> = {}): DeployReporterToken {
  return {
    id: 'rpt_1',
    name: 'deploy chain',
    scopes: ['deploy.report'],
    createdAt: '2026-12-10T09:00:00Z',
    createdBy: 'usr_owner',
    expiresAt: null,
    lastUsedAt: null,
    revokedAt: null,
    ...overrides,
  };
}

/** Three listed tokens in server order (oldest first), plus one revoked token the section leaves out. */
export function reporterTokens(): DeployReporterToken[] {
  return [
    reporterToken({ id: 'rpt_old', name: 'old chain', createdAt: '2026-12-01T09:00:00Z', expiresAt: '2026-12-05T00:00:00Z' }),
    reporterToken({ id: 'rpt_revoked', name: 'revoked chain', createdAt: '2026-12-02T09:00:00Z', revokedAt: '2026-12-03T09:00:00Z' }),
    reporterToken({ id: 'rpt_mid', name: 'stage chain', createdAt: '2026-12-08T09:00:00Z', createdBy: null }),
    reporterToken({ id: 'rpt_new', name: 'prod chain', createdAt: '2026-12-15T09:00:00Z', expiresAt: '2027-06-30T23:59:59Z' }),
  ];
}
