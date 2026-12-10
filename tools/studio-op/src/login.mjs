import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { usage } from './args.mjs';
import { EXIT } from './exit-codes.mjs';
import { certifySession } from './device-key.mjs';
import { renderQr } from './qr.mjs';
import { AGENT_FILE, activeAgent, agentCall, signFromAgent, startAgent, digest } from './agent.mjs';
import { ORIGIN_SUFFIX, credentialFile, writeWindowsPrivateFile } from './credential.mjs';
import { OperationError, failure } from './studio.mjs';

export { keyThumbprint } from './agent.mjs';

/**
 * `studio-op login` (Dossier operator-elevated-session, ES-3, decision ES-D2
 * option S2): a terminal-started sign-in that the Owner confirms in Studio
 * with a fresh second factor. The terminal never sees a password, a factor or
 * a secret it would have to copy; the session it receives goes straight into
 * a private operator-session file and is never printed.
 */
export const SESSION_FILE = 'operator-session';
export const START_PATH = '/api/auth/operator-sign-in';
export const POLL_PATH = '/api/auth/operator-sign-in/poll';
const MAX_LABEL_LENGTH = 64;
/** Printed before the code when login runs without --agent: the Owner cannot confirm a sign-in while no operator agent exists. */
export const NO_AGENT_HINT = 'No --agent given. Confirming needs an operator agent; if none exists yet, create one in Settings > Access > Operator agents, then run studio-op login --agent "<name>".';
const UNREACHABLE_RETRIES = 5;
/** Printed by login and auth status when Studio refuses an operator session's reads with 403 (AGT-4734). */
export const ROLE_BINDING_HINT = 'Studio refused the read with 403: the operator agent has no role binding that grants it. '
  + 'The Owner adds one in Settings > Access > Role bindings: role Operator agent, workspace scope.';

/** Creates a private file and replaces the destination atomically. */
export function writePrivateFile(file, text) {
  fs.mkdirSync(path.dirname(file), { recursive: true, mode: 0o700 });
  const temporary = `${file}.${crypto.randomUUID()}.tmp`;
  try {
    if (process.platform === 'win32') writeWindowsPrivateFile(temporary, text);
    else {
      fs.writeFileSync(temporary, text, { mode: 0o600, flag: 'wx' });
      fs.chmodSync(temporary, 0o600);
    }
    fs.renameSync(temporary, file);
  } catch (error) {
    fs.rmSync(temporary, { force: true });
    throw error;
  }
}

/** The label the Owner recognises: OS user and machine name. */
export function defaultDeviceLabel() {
  let user = 'user';
  try { user = os.userInfo().username || user; } catch { /* no passwd entry */ }
  return `${user}@${os.hostname() || 'machine'}`.slice(0, MAX_LABEL_LENGTH);
}

/**
 * Makes the session the active credential of the config file in use, the
 * default studio-op.json or the one --config or STUDIO_OP_CONFIG names: sets
 * "credential" and removes "tokenFile", which outranks "credential"
 * (AGT-4734). The other keys stay as written; a relative path stays relative.
 */
function selectSessionCredential(configFile) {
  let saved = {};
  try { saved = JSON.parse(fs.readFileSync(configFile, 'utf8')); }
  catch (error) { if (error.code !== 'ENOENT') throw error; }
  const { tokenFile, ...kept } = saved;
  if (saved.credential === SESSION_FILE && tokenFile === undefined) return { updated: false, removedTokenFile: null, config: saved };
  const config = { ...kept, credential: SESSION_FILE };
  writePrivateFile(configFile, `${JSON.stringify(config, null, 2)}\n`);
  return { updated: true, removedTokenFile: tokenFile ?? null, config };
}

/** Reads with the new session once; a 403 means the operator agent has no role binding. Advisory only. */
async function probeRoleBinding(ctx, token) {
  try {
    const target = ctx.client.url('/api/operator/decisions', { limit: 1 });
    const proof = await signFromAgent(ctx.configDir, token, 'GET', target);
    const answer = await ctx.client.send('GET', '/api/operator/decisions', { query: { limit: 1 },
      headers: { Authorization: `Bearer ${token}`, ...(proof ? { DPoP: proof } : {}) } });
    return answer.status === 403 ? 'missing' : answer.status >= 200 && answer.status < 300 ? 'present' : 'unknown';
  } catch { return 'unknown'; }
}

const sleep = (ms, signal) => new Promise(resolve => {
  const timer = setTimeout(resolve, ms);
  signal?.addEventListener('abort', () => { clearTimeout(timer); resolve(); }, { once: true });
});

/**
 * Runs the sign-in: start, print the code, the link and a QR code, poll at
 * the interval Studio names until the Owner confirms or denies or the code
 * expires, then write the session file.
 */
export async function login(ctx, options, { wait = sleep, now = () => Date.now(), agentFactory = startAgent, deviceKeyFactory = null } = {}) {
  const label = (options.label ?? defaultDeviceLabel()).trim();
  if (!label || label.length > MAX_LABEL_LENGTH || /\p{Cc}/u.test(label))
    throw usage('invalid-option', `--label must be 1 to ${MAX_LABEL_LENGTH} printable characters.`);
  const lifetimeHours = options.lifetime === undefined ? null : ({ '8h': 8, '24h': 24, '7d': 168, '30d': 720 })[options.lifetime];
  if (lifetimeHours === undefined) throw usage('invalid-option', '--lifetime must be 8h, 24h, 7d or 30d.');
  // A token from the environment or --token-file outranks every config credential: the new
  // session would be written but never used. Refuse before the Owner confirms anything.
  if (ctx.tokenOverride)
    throw usage('login-credential-outranked', `${ctx.tokenOverride} outranks the operator session that login would write, so studio-op would keep using that token. `
      + `Run studio-op login without ${ctx.tokenOverride.startsWith('--') ? 'that option' : 'that variable set'}.`);
  const key = await agentFactory(ctx.configDir);
  let attached = false;
  try {
    fs.rmSync(path.join(ctx.configDir, 'operator-session-ended'), { force: true });
    // Retire the ES-3 disk key without reading it. Every sign-in gets a fresh memory key.
    fs.rmSync(path.join(ctx.configDir, 'operator-device-key.json'), { force: true });
    ctx.output.note('Created a session key in the resident studio-op agent memory.');

    const started = await ctx.client.request('POST', START_PATH, { body: {
      publicKey: key.publicJwk, deviceLabel: label, operatorAgent: options.agent ?? null, classes: options.class ?? [], lifetimeHours,
    } });
    let certification, bindingNote, expectedBinding;
    if (deviceKeyFactory) {
      const { provider, note } = deviceKeyFactory(ctx.configDir, { hardwareDeviceKeys: ctx.config.hardwareDeviceKeys });
      bindingNote = note; expectedBinding = provider.bindingKind;
      try { certification = certifySession(provider, key.thumbprint, started.signInId); }
      catch { bindingNote = 'Device binding: memory. Hardware signing failed; using the resident session key.'; }
    } else {
      const prepared = await agentCall(key.endpoint, { operation: 'certify', signInId: started.signInId });
      certification = prepared.certification; bindingNote = prepared.note;
      expectedBinding = certification?.bindingKind;
    }
    if (certification) {
      const { proof } = await agentCall(key.endpoint, { operation: 'poll', url: String(ctx.client.url(POLL_PATH)), pollHandle: started.pollHandle });
      // Register certification before displaying the code to the Owner.
      let certified;
      try {
        certified = await ctx.client.send('POST', POLL_PATH, { body: { pollHandle: started.pollHandle, certification }, headers: { DPoP: proof } });
      } catch {
        // Certification is optional. Normal signed polling still enforces the sign-in outcome.
      }
      if (certified?.status !== 200 || certified.body?.bindingKind !== expectedBinding)
        bindingNote = 'Device binding: memory. Studio could not verify the device certification; this device is unknown.';
    }
    ctx.output.note(bindingNote);
    // The start route is anonymous, so Studio does not say whether an operator agent exists; without --agent, name the prerequisite.
    if (!options.agent) ctx.output.note(NO_AGENT_HINT);
    ctx.output.note([
      '',
      `Confirm this sign-in in Studio as the Owner, with your second factor.`,
      '',
      `  Code:   ${started.userCode}`,
      `  Open:   ${started.verificationUriComplete}`,
      `  Or go to ${started.verificationUri} and enter the code.`,
      `  Device: ${label}, key ${key.thumbprint}`,
      '',
      ...(options.noQr ? [] : [renderQr(started.verificationUriComplete), '']),
      `Waiting for the confirmation (the code expires at ${started.expiresAt})...`,
    ].join('\n'));

    let interval = Math.max(1, Number(started.interval) || 5);
    const deadline = Date.parse(started.expiresAt) + 30_000;
    let unreachable = 0;
    for (;;) {
      await wait(interval * 1000);
      if (now() > deadline)
        throw new OperationError('sign-in-expired', 'The code expired before the Owner confirmed it. Run studio-op login again.',
          { exitCode: EXIT.SIGN_IN_EXPIRED });
      let answer;
      try {
        const { proof } = await agentCall(key.endpoint, { operation: 'poll', url: String(ctx.client.url(POLL_PATH)), pollHandle: started.pollHandle });
        answer = await ctx.client.send('POST', POLL_PATH, { body: { pollHandle: started.pollHandle }, headers: { DPoP: proof } });
      }
      catch (error) {
        if (error.code !== 'studio-unreachable' || ++unreachable > UNREACHABLE_RETRIES) throw error;
        ctx.output.note(`Studio did not answer; trying again in ${interval} s.`);
        continue;
      }
      unreachable = 0;
      if (answer.status < 200 || answer.status >= 300) throw failure('POST', POLL_PATH, answer);
      const body = answer.body ?? {};
      switch (body.status) {
        case 'pending':
          continue;
        case 'slow-down':
          // Studio names the raised interval (RFC 8628: five seconds more each time).
          interval = Math.max(interval, Number(body.interval) || interval + 5);
          continue;
        case 'denied':
          throw new OperationError('sign-in-denied', body.message ?? 'The Owner denied this sign-in.', { exitCode: EXIT.SIGN_IN_DENIED });
        case 'expired':
          throw new OperationError('sign-in-expired', body.message ?? 'The code expired. Run studio-op login again.',
            { exitCode: EXIT.SIGN_IN_EXPIRED });
        case 'session': {
          if (typeof body.token !== 'string' || !body.token.startsWith('oas.'))
            throw new OperationError('sign-in-invalid-answer', 'Studio answered without an operator session.', { exitCode: EXIT.FAILURE });
          // From here on every line studio-op writes masks the new token.
          ctx.output.protect(body.token);
          const file = path.join(ctx.configDir, SESSION_FILE);
          const attachment = await agentCall(key.endpoint, {
            operation: 'attach', token: body.token, expiresAt: body.expiresAt, sessionId: body.sessionId,
            keyExpiresAt: body.keyExpiresAt, bindingKind: body.bindingKind ?? 'memory', baseUrl: ctx.client.base.href,
          });
          if (attachment.attached !== true) throw new Error('The resident signer did not attach the session.');
          const previous = activeAgent(ctx.configDir);
          // Both tokens can find their signer while the session file is replaced, including if its write fails.
          writePrivateFile(path.join(ctx.configDir, AGENT_FILE), JSON.stringify({
            endpoint: key.endpoint, tokenHash: digest(body.token), thumbprint: key.thumbprint,
            ...(previous && { previous: { endpoint: previous.endpoint, tokenHash: previous.tokenHash, thumbprint: previous.thumbprint } }),
          }));
          writePrivateFile(file, `${body.token}\n`);
          // After the session file, so a failed write can never bind the previous session to this origin.
          writePrivateFile(`${file}${ORIGIN_SUFFIX}`, `${ctx.client.base.origin}\n`);
          attached = true;
          if (previous) await agentCall(previous.endpoint, { operation: 'stop' }).catch(() => {});
          const configFile = ctx.configFile ?? path.join(ctx.configDir, 'studio-op.json');
          const selection = selectSessionCredential(configFile);
          // Read the selection back the way every later command does; never report a switch that did not happen.
          const active = credentialFile(ctx.home, selection.config, ctx.configDir);
          if (path.resolve(active.file) !== path.resolve(file))
            throw new OperationError('login-credential-not-active',
              `The session is in ${file}, but ${configFile} still selects ${active.file}. Set "credential": "operator-session" there and remove "tokenFile".`,
              { exitCode: EXIT.FAILURE });
          const roleBinding = await probeRoleBinding(ctx, body.token);
          if (roleBinding === 'missing') ctx.output.note(ROLE_BINDING_HINT);
          const mode = process.platform === 'win32' ? null : '600';
          const data = {
            operatorAgentId: body.operatorAgentId, sessionId: body.sessionId, actor: body.actor, delegatedBy: body.delegatedBy,
            expiresAt: body.expiresAt, chosenEnd: body.chosenEnd, idleEnd: body.idleEnd, classes: body.classes ?? [], keyThumbprint: body.keyThumbprint ?? key.thumbprint,
            bindingKind: body.bindingKind ?? 'memory', deviceLabel: label, file, origin: ctx.client.base.origin, mode,
            configUpdated: selection.updated, configFile, removedTokenFile: selection.removedTokenFile,
            activeCredential: { name: active.name, file: active.file }, roleBinding,
          };
          return { data, text: [
            `Signed in as ${body.actor}, delegated by ${body.delegatedBy}, ${body.chosenEnd === null ? 'until revoked' : `until ${body.chosenEnd ?? body.expiresAt}`}.`,
            `Session written to ${file} (${mode ? `mode ${mode}` : 'owner-only ACL'}), bound to ${ctx.client.base.origin}.`,
            `Active credential: operator-session (${active.file}), selected in ${configFile}.`,
            selection.removedTokenFile ? `Removed "tokenFile": "${selection.removedTokenFile}" from ${configFile}; it outranked the session. Put it back to use that token again.` : null,
            roleBinding === 'missing' ? ROLE_BINDING_HINT : null,
            (body.classes ?? []).length ? `Action classes recorded: ${body.classes.join(', ')}.` : null,
            'Check it with: studio-op auth status',
          ].filter(Boolean).join('\n') };
        }
        default:
          throw new OperationError('sign-in-invalid-answer', `Studio answered the poll with "${body.status}".`, { exitCode: EXIT.FAILURE });
      }
    }
  } finally {
    if (!attached) await agentCall(key.endpoint, { operation: 'stop' }).catch(() => {});
  }
}
