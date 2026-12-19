/**
 * API tokens created in Settings > Access (`POST /api/auth/api-tokens`,
 * AGT-4748): one token, one role, the projects it reaches, and an expiry.
 * The secret is shown once; the studio-op setup line names the config path
 * and the token file and never carries the token itself.
 */

export type ApiTokenRole = 'operator' | 'viewer';

export interface ApiTokenRoleChoice {
  role: ApiTokenRole;
  label: string;
  /** What the role can do, in one line. */
  explanation: string;
}

export const API_TOKEN_ROLES: readonly ApiTokenRoleChoice[] = [
  {
    role: 'operator',
    label: 'Operator',
    explanation: 'Runs the board through studio-op: moves, steers, accepts and archives cards, routes models and drains hosts. '
      + 'Secrets, access and installation settings stay with you; confirmation levels decide what waits for you.',
  },
  { role: 'viewer', label: 'Viewer', explanation: 'Reads boards, cards, runs and logs. It cannot change anything.' },
];

export const API_TOKEN_LIFETIMES = [7, 30, 90, 365] as const;
export const DEFAULT_API_TOKEN_DAYS = 30;
/** The grant value for every project, present and future. */
export const ALL_PROJECTS = '*';

export interface ApiTokenView {
  id: string;
  name: string;
  role: string;
  projects: string[];
  createdBy: string;
  createdAt: string;
  expiresAt: string;
  lastUsedAt: string | null;
  revokedAt: string | null;
}

export interface CreatedApiToken {
  token: ApiTokenView;
  secret: string;
}

export const STUDIO_OP_CONFIG_PATH = '~/.config/agent-studio/studio-op.json';
export const STUDIO_OP_TOKEN_PATH = '~/.config/agent-studio/operator-token';

/**
 * One shell line, run as the agent user: it writes the studio-op config with
 * this Studio's origin, then waits for the token on standard input, so the
 * token never appears in an argument, a variable, or the shell history.
 * `umask 077` keeps the token file owner-only, as studio-op requires.
 */
export function studioOpSetupLine(origin: string): string {
  const config = JSON.stringify({ url: origin.replace(/\/+$/, ''), tokenFile: 'operator-token' });
  return `umask 077 && mkdir -p ~/.config/agent-studio && printf '%s\\n' '${config}' > ${STUDIO_OP_CONFIG_PATH} `
    + `&& cat > ${STUDIO_OP_TOKEN_PATH}`;
}
