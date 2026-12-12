import fs from 'node:fs';
import path from 'node:path';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

/**
 * Credentials come from a named environment variable or an owner-only file.
 * Only file paths, never secret values, are accepted as CLI options.
 */
export const CONFIG_SEGMENTS = ['.config', 'agent-studio'];

/** The two credential files the Owner may write; the config picks one. */
export const CREDENTIAL_FILES = Object.freeze({
  'operator-token': 'api-token',
  'operator-session': 'operator-session',
});

export const DEFAULT_CREDENTIAL = 'operator-token';

/** Beside a session file, the Studio origin that `studio-op login` signed in to. */
export const ORIGIN_SUFFIX = '-origin';

/** Compatibility environment variable used by the task-api scripts. */
export const RETIRED_TOKEN_VARIABLE = ['AGENT', 'STUDIO', 'API', 'TOKEN'].join('_');

/**
 * Studio-issued bearer shapes: <prefix>.<id>.<secret>. The prefixes cover API
 * tokens (api), service-account tokens (sat), operator sessions (oas), the
 * poll handle of a terminal sign-in (osp) and the other secrets Studio
 * issues, so a pasted one is masked too.
 */
const TOKEN_SHAPE = /\b(?:api|sat|oas|osp|inv|rnr|enr|ssn|otl)\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{16,}/g;
const BEARER_VALUE = /\b(Bearer\s+)[^\s"',;}]+/gi;
export const REDACTED = '[redacted-token]';

/** A refusal with a stable code; its message never contains the token. */
export class CredentialError extends Error {
  constructor(code, message) {
    super(message);
    this.name = 'CredentialError';
    this.code = code;
  }
}

export function configDirectory(home) {
  return path.join(home, ...CONFIG_SEGMENTS);
}

export function isTokenShaped(text) {
  return new RegExp(TOKEN_SHAPE.source).test(String(text));
}

/** Replaces the token, any token-shaped value and bearer header values. */
export function redact(text, token = null) {
  let value = String(text);
  if (token) value = value.split(token).join(REDACTED);
  return value.replace(TOKEN_SHAPE, REDACTED).replace(BEARER_VALUE, `$1${REDACTED}`);
}

/**
 * Refuse token arguments and unexpected environment carriers. The two named
 * credential variables are consumed and redacted by the CLI.
 */
export function refuseTokenCarriers({ env, argv }) {
  const allowed = new Set([RETIRED_TOKEN_VARIABLE, 'STUDIO_OP_TOKEN']);
  const carrier = Object.entries(env).find(([key, value]) => !allowed.has(key) && value && isTokenShaped(value));
  if (carrier)
    throw new CredentialError('token-environment-refused',
      `The environment variable ${carrier[0]} holds a token-shaped value. Use STUDIO_OP_TOKEN or an owner-only credential file.`);
  if (argv.some(arg => /^--token(?:=|$)/i.test(arg)))
    throw new CredentialError('token-argument-refused',
      'studio-op has no token option. Store the token in its file (studio-op auth status names the path).');
  if (argv.some(isTokenShaped))
    throw new CredentialError('token-argument-refused',
      'A token-shaped value was passed on the command line. Remove it; if it is a real token, ask the Owner to revoke it.');
}

/** A configured tokenFile path, or one of the two standard credential names in the config directory. */
export function credentialFile(home, config, directory = configDirectory(home)) {
  if (config.tokenFile) return { name: 'custom', file: path.resolve(config.tokenFile), kind: 'api-token' };
  const name = config.credential ?? DEFAULT_CREDENTIAL;
  if (!Object.hasOwn(CREDENTIAL_FILES, name))
    throw new CredentialError('credential-name-invalid',
      `The config value "credential" must be ${Object.keys(CREDENTIAL_FILES).join(' or ')}.`);
  return { name, file: path.join(directory, name), kind: CREDENTIAL_FILES[name] };
}

function windowsCredentialAcl(operation, file, input) {
  return execFileSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File',
    fileURLToPath(new URL('../native/credential-acl.ps1', import.meta.url)), operation, file],
  { input, stdio: ['pipe', 'pipe', 'pipe'], encoding: 'utf8', windowsHide: true, timeout: 5000 });
}

export function writeWindowsPrivateFile(file, text) {
  try { windowsCredentialAcl('Create', file, text); }
  catch { throw new CredentialError('token-file-permissions', `Cannot create a private file at ${file}. Check the directory ACL with icacls.`); }
}

// Quote a literal path for Windows PowerShell, including paths with apostrophes.
const icacls = file => `icacls '${file.replaceAll("'", "''")}'`;

/**
 * Inspects the selected credential file without reading the secret. Used by
 * `auth status` and before every read.
 */
export function inspectCredential(home, config) {
  const selected = credentialFile(home, config);
  let stat;
  try { stat = fs.lstatSync(selected.file); }
  catch (error) {
    if (error.code === 'ENOENT') return { ...selected, exists: false };
    throw new CredentialError('token-file-unreadable', `Cannot read ${selected.file} (${error.code}).`);
  }
  const mode = stat.mode & 0o777;
  const info = { ...selected, exists: true, regular: stat.isFile(), mode: null, ownerOnly: null, ownedByUser: null };
  if (process.platform !== 'win32')
    return { ...info, mode: mode.toString(8).padStart(3, '0'), ownerOnly: (mode & 0o077) === 0,
      ownedByUser: stat.uid === process.getuid() };
  if (!info.regular) return info;
  try {
    const { user, ownedByUser, untrusted } = JSON.parse(windowsCredentialAcl('Inspect', info.file));
    const command = icacls(info.file);
    return { ...info, ownedByUser, ownerOnly: untrusted.length === 0,
      ownerFix: `${command} /setowner '*${user}'`,
      permissionsFix: [`${command} /inheritance:r /grant:r '*${user}:(F)'`,
        ...(untrusted.length ? [`${command} /remove:g ${untrusted.map(sid => `'*${sid}'`).join(' ')}`] : [])].join('\n') };
  } catch (error) {
    // Inspect only accesses ACL metadata. Use its stderr, without command or stack details.
    const firstLine = error.stderr?.trim().split(/[\r\n]/, 1)[0];
    return { ...info, permissionsFix: icacls(info.file), inspectionError: firstLine ? redact(firstLine) : null };
  }
}

export function credentialStatus({ file, name, kind, exists, mode, ownerOnly, ownedByUser }) {
  return { file, name, kind, exists, mode: mode ?? null, ownerOnly: ownerOnly ?? null, ownedByUser: ownedByUser ?? null };
}

function credentialFileError(info, code, message) {
  return Object.assign(new CredentialError(code, message), { credential: credentialStatus(info) });
}

/**
 * Reads the selected credential file. Returns null when it does not exist.
 * Refuses a file that is not a regular file of the current user, or that
 * group or others may read, write, or execute.
 */
export function readCredential({ home, config }) {
  const contents = readPrivateCredentialFile({ home, config });
  if (!contents) return null;
  const { info, text: token } = contents;
  if (!token) throw new CredentialError('token-file-empty', `${info.file} is empty.`);
  if (/\s/.test(token)) throw new CredentialError('token-file-invalid', `${info.file} must hold exactly one token.`);
  const origin = info.kind === 'operator-session' ? recordedOrigin(info.file) : null;
  return { token, file: info.file, kind: info.kind, name: info.name, origin };
}

function readPrivateCredentialFile({ home, config }) {
  const info = inspectCredential(home, config);
  if (!info.exists && (config.credential !== undefined || config.tokenFile !== undefined))
    throw new CredentialError('token-file-missing', `The config selects ${info.file}, which does not exist.`);
  if (!info.exists) return null;
  if (!info.regular)
    throw new CredentialError('token-file-not-regular', `${info.file} must be a regular file, not a link or directory.`);
  if (info.ownedByUser === false)
    throw credentialFileError(info, 'token-file-owner',
      `${info.file} must belong to the user who runs studio-op.${info.ownerFix ? ` Run ${info.ownerFix}` : ''}`);
  if (!info.ownerOnly) {
    const detail = info.mode !== null ? `is accessible to group or others (mode ${info.mode}). Run chmod 600 ${info.file}`
      : info.ownerOnly === null ? `has an ACL that studio-op could not verify.${info.inspectionError ? ` ${info.inspectionError}` : ''} Inspect it with ${info.permissionsFix}`
      : `grants access to another principal. Run these commands in PowerShell:\n${info.permissionsFix}`;
    throw credentialFileError(info, 'token-file-permissions', `${info.file} ${detail}`);
  }
  return { info, text: fs.readFileSync(info.file, 'utf8').trim() };
}

export function readTeamMemberOwnerSession(home, file) {
  const { info, text } = readPrivateCredentialFile({ home, config: { tokenFile: file } });
  const invalid = () => new CredentialError('owner-session-file-invalid',
    'The Owner session file must contain the Studio origin, session cookie value and CSRF token as JSON.');
  let contents;
  try { contents = JSON.parse(text); } catch { throw invalid(); }
  const { origin, session, csrf } = contents ?? {};
  if (typeof session !== 'string' || !/^ssn\.[0-9a-f]{32}\.[A-Za-z0-9_-]{16,}$/.test(session)
      || typeof csrf !== 'string' || !/^[A-Za-z0-9_~-]+$/.test(csrf) || typeof origin !== 'string') throw invalid();
  let url;
  try { url = new URL(origin); } catch { throw invalid(); }
  if (!['https:', 'http:'].includes(url.protocol) || url.origin !== origin || origin.includes(session) || origin.includes(csrf))
    throw invalid();
  return { kind: 'team-member-owner-session', token: session, csrf, origin, file: info.file };
}

/**
 * The origin recorded beside a session file, or null for a session written
 * before origins were recorded; the config `url` then anchors it.
 */
export function recordedOrigin(file) {
  try { return fs.readFileSync(`${file}${ORIGIN_SUFFIX}`, 'utf8').trim(); }
  catch (error) {
    if (error.code === 'ENOENT') return null;
    throw new CredentialError('token-file-unreadable', `Cannot read ${file}${ORIGIN_SUFFIX} (${error.code}).`);
  }
}

/** The public parts of a token: its kind prefix and id. Never the secret. */
export function describeToken(token) {
  const [prefix, id] = String(token).split('.');
  return { prefix: prefix ?? null, id: /^[0-9a-f]{32}$/.test(id ?? '') ? id : null };
}
