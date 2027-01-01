import net from 'node:net';
import { signFromAgent, stopAgent } from './agent.mjs';
import { CredentialError } from './credential.mjs';
import { EXIT, httpExitCode } from './exit-codes.mjs';

const REQUEST_TIMEOUT_MS = 30_000;
/** How often a waiting request reads its approval; the Owner decides within 15 minutes (AGT-4747). */
const APPROVAL_POLL_MS = 3_000;
const APPROVAL_WAIT_LIMIT_MS = 16 * 60_000;
/**
 * Git Bash on Windows rewrites an argument such as /api/tasks into
 * C:/Program Files/Git/api/tasks before Node starts (AGT-4734, AGT-4783): a
 * drive letter, then the Git installation, then the API path. No API path
 * starts with a drive letter, so such a path is always a converted one.
 */
const DRIVE_PATH = /^[A-Za-z]:[\\/]/;
const MSYS_API = /^[A-Za-z]:[\\/](?:[^?]*?[\\/])?(api(?:[\\/?].*)?)$/is;
const MSYS_HINT = 'Run the command with MSYS_NO_PATHCONV=1, for example MSYS_NO_PATHCONV=1 studio-op get /api/operator/coding-capacity, '
  + 'or write the path without its leading slash: studio-op get api/operator/coding-capacity.';

/**
 * The API path studio-op sends for a path argument. `api/tasks` gains its
 * leading slash. A path Git Bash (MSYS) converted is restored from its first
 * `api` segment and reported as `restoredFrom`; a converted path without one
 * fails with `invalid-path` naming the cause. Any other path stays as written.
 */
export function apiPath(path) {
  if (typeof path !== 'string' || !path)
    throw new OperationError('invalid-path', 'Use an API path on this Studio origin, such as /api/tasks or api/tasks.', { exitCode: EXIT.USAGE });
  if (DRIVE_PATH.test(path)) {
    const converted = path.match(MSYS_API);
    if (!converted)
      throw new OperationError('invalid-path', `"${path}" looks like a path Git Bash (MSYS) converted to a Windows path before `
        + `studio-op saw it, and it holds no api segment to restore. ${MSYS_HINT}`, { exitCode: EXIT.USAGE });
    const [route, query] = converted[1].split(/\?(.*)/s, 2);
    return { path: `/${route.replaceAll('\\', '/')}${query !== undefined ? `?${query}` : ''}`, restoredFrom: path };
  }
  // A relative API path; a scheme such as https: stays as written and fails the origin check below.
  if (/^[^/\\:?#]+(?:[/?]|$)/.test(path)) return { path: `/${path}`, restoredFrom: null };
  return { path, restoredFrom: null };
}

/** The stderr note for a path {@link apiPath} restored. */
export function restoredPathNote({ path, restoredFrom }) {
  return `studio-op received "${restoredFrom}", which Git Bash (MSYS) converted from an API path; sending ${path}. `
    + 'Set MSYS_NO_PATHCONV=1 or write the path without its leading slash to avoid the conversion.';
}

/** A failed operation with a stable code, the exit code, and the Studio answer. */
export class OperationError extends Error {
  constructor(code, message, { exitCode = EXIT.FAILURE, status = null, body = null } = {}) {
    super(message);
    this.name = 'OperationError';
    this.code = code;
    this.exitCode = exitCode;
    this.status = status;
    this.body = body;
  }
}

/**
 * A URL host name that is a loopback address: exactly `localhost`, `::1`, or
 * an IPv4 literal in 127.0.0.0/8. A DNS name such as `127.example.com` is not.
 */
export function isLoopback(hostname) {
  if (hostname === 'localhost' || hostname === '::1' || hostname === '[::1]') return true;
  return net.isIPv4(hostname) && Number(hostname.split('.')[0]) === 127;
}

/**
 * The HTTP client of one invocation. Every request carries the bearer from
 * the token file, when there is one, and the client attribution header. A
 * token goes only to the origin it belongs to (`origin`), and only over HTTPS
 * or to a loopback address; a networked origin without a token file is
 * refused before the first request.
 */
export class StudioClient {
  constructor({ url, credential, clientId, anonymous = false, configDir, origin = null, notify = null, waitForApproval = false,
    approvalPollMs = APPROVAL_POLL_MS, sleep = ms => new Promise(resolve => setTimeout(resolve, ms)) }) {
    let base;
    try { base = new URL(url); }
    catch { throw new OperationError('invalid-url', `The Studio URL "${url}" is not a URL.`, { exitCode: EXIT.USAGE }); }
    if (base.protocol !== 'http:' && base.protocol !== 'https:')
      throw new OperationError('invalid-url', 'The Studio URL must use HTTP or HTTPS.', { exitCode: EXIT.USAGE });
    if (origin !== null && base.origin !== origin)
      throw new CredentialError('origin-mismatch', credential
        ? `The credential belongs to ${origin}, not ${base.origin}. Change the origin only through "url" in studio-op.json${credential.kind === 'operator-session' ? ', then run studio-op login' : ''}.`
        : `studio-op.json binds the sign-in to ${origin}, not ${base.origin}. Change the origin only through "url" in studio-op.json.`);
    const loopback = isLoopback(base.hostname);
    if (credential && base.protocol === 'http:' && !loopback)
      throw new CredentialError('token-requires-https', 'A token is sent only over HTTPS or to a loopback address.');
    // A sign-in receives a session, so it needs the same transport a token needs.
    if (anonymous && base.protocol === 'http:' && !loopback)
      throw new CredentialError('token-requires-https', 'A sign-in receives a session only over HTTPS or from a loopback address.');
    if (!anonymous && !credential && !(base.protocol === 'http:' && loopback))
      throw new CredentialError('token-file-missing',
        'A networked Studio needs a token file. Run studio-op auth status for the path and setup.');
    this.base = base;
    this.credential = credential;
    this.clientId = clientId;
    this.configDir = configDir;
    // AGT-4747: a request at level click or second-factor prints its link at once; with --wait it
    // waits for the Owner's decision and repeats the exact request under the approval.
    this.notify = notify;
    this.waitForApproval = waitForApproval;
    this.approvalPollMs = approvalPollMs;
    this.sleep = sleep;
  }

  headers(extra = {}) {
    const owner = this.credential?.kind === 'team-member-owner-session' ? this.credential : null;
    const cookie = this.base.protocol === 'https:' ? '__Host-agentstudio-session' : 'agentstudio-session';
    return {
      Accept: 'application/json',
      'X-Client-Id': this.clientId,
      ...(owner ? { Cookie: `${cookie}=${owner.token}`, 'X-CSRF-Token': owner.csrf, Origin: owner.origin }
        : this.credential ? { Authorization: `Bearer ${this.credential.token}` } : {}),
      ...extra,
    };
  }

  async signedHeaders(method, url, extra = {}) {
    const proof = this.credential?.token.startsWith('oas.') && this.configDir
      ? await signFromAgent(this.configDir, this.credential.token, method, url) : null;
    return this.headers({ ...extra, ...(proof ? { DPoP: proof } : {}) });
  }

  url(path, query = {}) {
    // Keep a path prefix of the configured origin, such as https://host/studio/.
    const root = this.base.href.endsWith('/') ? this.base.href : `${this.base.href}/`;
    ({ path } = apiPath(path));
    if (!path.startsWith('/') || path.startsWith('//') || /[\\#]/.test(path))
      throw new OperationError('invalid-path', 'Use an API path on this Studio origin, such as /api/tasks or api/tasks.', { exitCode: EXIT.USAGE });
    const target = new URL(path.replace(/^\/+/, ''), root);
    if (target.origin !== this.base.origin)
      throw new OperationError('invalid-path', 'The request must stay on the Studio origin.', { exitCode: EXIT.USAGE });
    for (const [key, value] of Object.entries(query))
      if (value !== undefined && value !== null && value !== '') target.searchParams.set(key, String(value));
    return target;
  }

  /** Sends one request and returns { status, body, headers } without judging the status. */
  async send(method, path, { query, body, headers, signal } = {}) {
    let response;
    const target = this.url(path, query);
    const requestHeaders = await this.signedHeaders(method, target, { ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}), ...headers });
    try {
      response = await fetch(target, {
        method, redirect: 'manual',
        headers: requestHeaders,
        body: body !== undefined ? JSON.stringify(body) : undefined,
        signal: signal ?? AbortSignal.timeout(REQUEST_TIMEOUT_MS),
      });
    } catch (error) {
      throw new OperationError('studio-unreachable',
        `Studio at ${this.base.origin} did not answer (${error.cause?.code ?? error.name}).`, { exitCode: EXIT.UNREACHABLE });
    }
    if (response.status === 401 && requestHeaders.DPoP && this.configDir) await stopAgent(this.configDir);
    const text = await response.text();
    let parsed = null;
    if (text) {
      try { parsed = JSON.parse(text); } catch { parsed = { message: text }; }
    }
    return { status: response.status, body: parsed, headers: response.headers };
  }

  /**
   * Sends one request and throws an {@link OperationError} for any non-2xx
   * answer. A request that waits for the Owner (403 approval-required) prints
   * its confirmation link at once; with --wait the client waits for the
   * decision and repeats the exact request with the approval header.
   */
  async request(method, path, options = {}) {
    const answer = await this.send(method, path, options);
    if (answer.status >= 200 && answer.status < 300) return answer.body;
    const waiting = waitingApproval(answer);
    if (!waiting) throw failure(method, path, answer);
    const root = this.base.href.endsWith('/') ? this.base.href : `${this.base.href}/`;
    const link = waiting.link ?? `${root}#/workspace/settings/access?approval=${encodeURIComponent(waiting.approvalId)}`;
    this.notify?.(`Waiting for the Owner: ${options.approvalLabel ?? waiting.operation ?? 'this request'} at confirmation level ${waiting.level ?? 'second-factor'}. `
      + `Confirm at ${link}`);
    if (!this.waitForApproval) throw failure(method, path, answer);
    const decided = await this.awaitApproval(waiting.approvalId);
    if (decided.state !== 'approved')
      throw new OperationError(`approval-${decided.state}`,
        `${method} ${path}: the Owner's decision on approval ${waiting.approvalId} is ${decided.state}`
          + `${decided.decisionNote ? ` (${decided.decisionNote})` : ''}. ${levelLine(waiting)}`,
        { exitCode: decided.state === 'rejected' ? EXIT.FORBIDDEN : EXIT.APPROVAL_REQUIRED, status: 403,
          body: { ...answer.body, approval: decided } });
    const repeated = await this.send(method, path,
      { ...options, headers: { ...options.headers, 'X-Operator-Approval': waiting.approvalId } });
    if (repeated.status >= 200 && repeated.status < 300) return repeated.body;
    throw failure(method, path, repeated);
  }

  /** Reads the caller's own approval request until the Owner decided it or it lapsed. */
  async awaitApproval(approvalId) {
    const path = `/api/operator/approvals/${encodeURIComponent(approvalId)}`;
    const deadline = Date.now() + APPROVAL_WAIT_LIMIT_MS;
    for (;;) {
      const read = await this.send('GET', path);
      if (read.status < 200 || read.status >= 300) throw failure('GET', path, read);
      if (read.body?.state !== 'pending') return read.body;
      if (Date.now() >= deadline) return { ...read.body, state: 'expired' };
      await this.sleep(this.approvalPollMs);
    }
  }

  /** Opens the decision stream; returns the fetch response with a readable body. */
  async stream(path, { query, signal }) {
    let response;
    const target = this.url(path, query);
    const requestHeaders = await this.signedHeaders('GET', target, { Accept: 'text/event-stream' });
    try {
      response = await fetch(target, {
        redirect: 'manual', headers: requestHeaders,
        signal,
      });
    } catch (error) {
      if (signal?.aborted) throw error;
      throw new OperationError('studio-unreachable',
        `Studio at ${this.base.origin} did not answer (${error.cause?.code ?? error.name}).`, { exitCode: EXIT.UNREACHABLE });
    }
    if (response.status === 401 && requestHeaders.DPoP && this.configDir) await stopAgent(this.configDir);
    if (!response.ok) {
      const text = await response.text();
      let body = null;
      try { body = JSON.parse(text); } catch { body = { message: text }; }
      throw failure('GET', path, { status: response.status, body });
    }
    return response;
  }
}

/** The waiting approval of a 403 answer, or null. */
function waitingApproval({ status, body }) {
  const code = body?.error ?? body?.code;
  return status === 403 && code === 'approval-required' && typeof body?.approvalId === 'string' && body.approvalId
    ? body : null;
}

/** AGT-4747: every refusal that names a confirmation level also names the switch that changes it. */
function levelLine(body) {
  return body?.level ? `Level ${body.level}; the Owner changes it at ${body.levelSwitch ?? 'Settings > Access > Confirmation levels'}.` : '';
}

export function failure(method, path, { status, body }) {
  const slug = value => typeof value === 'string' && /^[a-z0-9-]+$/i.test(value) ? value : null;
  // Some routes answer `error: "<code>: <sentence>"`.
  const prefixed = typeof body?.error === 'string' ? body.error.match(/^([a-z0-9]+(?:-[a-z0-9]+)+): /)?.[1] ?? null : null;
  // The goal routes (AGT-4768) answer { errorCode, error: "<sentence>" }.
  const code = slug(body?.error) ?? slug(body?.code) ?? slug(body?.errorCode) ?? prefixed ?? (status === 401 ? 'unauthenticated' : status === 403 ? 'forbidden'
      : status === 404 ? 'not-found' : `http-${status}`);
  const detail = body?.message ?? (typeof body?.error === 'string' && body.error !== code ? body.error : null);
  const login = ['session-ended', 'renewal-device-key-missing', 'limit-lowered', 'dpop-required', 'dpop-key-mismatch'].includes(code)
    ? ' Run studio-op login.' : '';
  const level = body?.level && !String(detail ?? '').includes(`confirmation level ${body.level}`) ? ` ${levelLine(body)}` : '';
  return new OperationError(code, `${method} ${path} answered ${status} ${code}${detail ? `: ${detail}` : ''}${level}${login}`,
    { exitCode: httpExitCode(status, code), status, body });
}
