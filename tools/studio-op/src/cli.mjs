import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { parseArgs, usage } from './args.mjs';
import { COMMANDS as EXISTING_COMMANDS } from './commands.mjs';
import { workingSetCommands } from './working-set.mjs';
import { CredentialError, configDirectory, readCredential, refuseTokenCarriers } from './credential.mjs';
import { EXIT } from './exit-codes.mjs';
import { Output } from './output.mjs';
import { OperationError, StudioClient } from './studio.mjs';

const COMMANDS = { ...EXISTING_COMMANDS, ...workingSetCommands(EXISTING_COMMANDS) };

export const VERSION = '1.0.0';
export const CONFIG_FILE = 'studio-op.json';
export const DEFAULT_URL = 'http://127.0.0.1:5031';
const CONFIG_KEYS = new Set(['url', 'credential', 'clientId', 'hardwareDeviceKeys', 'tokenFile']);
const GROUPS = { auth: ['status'], deploy: ['plan'], host: ['drain', 'status', 'resume', 'set', 'reprobe'], log: ['append'], magazine: ['publish'], 'post-merge': ['lift-stop', 'run-again'], routing: ['drill', 'set-step'] };

/** Splits argv into the command name and its arguments. */
function commandOf(argv) {
  const [first, second] = argv;
  if (!first || first.startsWith('--')) return { name: null, rest: argv };
  if (GROUPS[first]) {
    if (GROUPS[first].includes(second)) return { name: `${first} ${second}`, rest: argv.slice(2) };
    if (first === 'log' || (first === 'routing' && (!second || second.startsWith('--'))))
      return { name: first, rest: argv.slice(1) };
    return { name: `${first} ${second ?? ''}`.trim(), rest: argv.slice(2) };
  }
  return { name: first, rest: argv.slice(1) };
}

/** The origin of a URL; an unparsable value stays as written so a comparison fails and names it. */
function originOf(value) {
  try { return new URL(value).origin; } catch { return value; }
}

function readConfig(directory, explicitFile) {
  const file = explicitFile ?? path.join(directory, CONFIG_FILE);
  let text;
  try { text = fs.readFileSync(file, 'utf8'); }
  catch (error) {
    if (error.code === 'ENOENT' && !explicitFile) return {};
    throw usage('config-unreadable', `Cannot read ${file} (${error.code}).`);
  }
  let config;
  try { config = JSON.parse(text); } catch { throw usage('config-invalid', `${file} is not valid JSON.`); }
  if (!config || typeof config !== 'object' || Array.isArray(config)) throw usage('config-invalid', `${file} must hold a JSON object.`);
  const unknown = Object.keys(config).filter(key => !CONFIG_KEYS.has(key));
  if (unknown.length > 0)
    throw usage('config-invalid', `${file} has unknown keys: ${unknown.join(', ')}. Allowed: ${[...CONFIG_KEYS].join(', ')}. A token never goes into this file.`);
  for (const key of ['url', 'credential', 'clientId', 'tokenFile'])
    if (config[key] !== undefined && (typeof config[key] !== 'string' || !config[key].trim()))
      throw usage('config-invalid', `The config key ${key} must be a nonempty string.`);
  if (config.tokenFile) config.tokenFile = path.resolve(path.dirname(file), config.tokenFile);
  return config;
}

export function helpText() {
  const width = Math.max(...Object.keys(COMMANDS).map(name => name.length));
  return [
    `studio-op ${VERSION}: operate Agent Studio from a coding-agent CLI or a terminal.`,
    '',
    'Usage: studio-op <command> [arguments] [--json] [--url <studio url>]',
    '',
    ...Object.entries(COMMANDS).map(([name, command]) => `  studio-op ${name.padEnd(width)}  ${command.summary}`),
    '',
    'Token: STUDIO_OP_TOKEN, AGENT_STUDIO_API_TOKEN, --token-file <path>, or the default owner-only file.',
    'or operator-session when studio-op.json sets "credential": "operator-session".',
    'studio-op login writes operator-session after the Owner confirms the sign-in in Studio.',
    'Origin: "url" in studio-op.json (or --config <path>); --url and STUDIO_OP_URL may only repeat it.',
    'Owner confirmation: a request at level click or second-factor prints its link at once and exits 12;',
    '--wait waits for the Owner and repeats the exact request once it is approved.',
    'Exit codes and setup: docs/operations/setup/studio-op.md',
  ].join('\n');
}

/**
 * Runs one studio-op invocation and returns its exit code. `env`, `home`
 * and the streams are injectable for tests; the binary passes the process.
 */
export async function main(argv, { env = process.env, home = os.homedir(), stdout = process.stdout,
  stderr = process.stderr } = {}) {
  const output = new Output({ stdout, stderr, json: argv.includes('--json') });
  for (const token of [env.STUDIO_OP_TOKEN, env.AGENT_STUDIO_API_TOKEN]) if (token) output.protect(token);
  const { name, rest } = commandOf(argv);
  try {
    // Reject secret arguments and unexpected credential carriers before making requests.
    refuseTokenCarriers({ env, argv });
    if (argv.includes('--version')) { stdout.write(`${VERSION}\n`); return EXIT.OK; }
    if (!name || name === 'help' || (argv.includes('--help') && !COMMANDS[name])) {
      stdout.write(`${helpText()}\n`);
      return name && name !== 'help' && !argv.includes('--help') ? EXIT.USAGE : EXIT.OK;
    }
    const command = COMMANDS[name];
    if (!command) throw usage('unknown-command', `Unknown command "${name}". Run studio-op --help.`);
    const { positionals, options } = parseArgs(rest, command.spec);
    if (options.help) { stdout.write(`studio-op ${name}: ${command.summary}\n`); return EXIT.OK; }

    const configDir = configDirectory(home);
    const config = { ...readConfig(configDir, options.config ?? env.STUDIO_OP_CONFIG),
      ...(options.tokenFile ? { tokenFile: path.resolve(options.tokenFile) } : {}) };
    const url = options.url ?? env.STUDIO_OP_URL ?? config.url ?? DEFAULT_URL;
    // `login` signs in without a credential; it never reads or sends the token file.
    const envToken = env.STUDIO_OP_TOKEN ?? env.AGENT_STUDIO_API_TOKEN;
    if (envToken) output.protect(envToken);
    if (envToken !== undefined && (!envToken.trim() || /\s/.test(envToken.trim())))
      throw new CredentialError('token-environment-invalid', 'The token environment variable must hold one nonempty token.');
    const credential = command.anonymous ? null : options.tokenFile
      ? readCredential({ home, config })
      : envToken ? { token: envToken.trim(), kind: 'api-token', name: 'environment' } : readCredential({ home, config });
    if (credential) output.protect(credential.token);
    // A credential is sent only to the origin it belongs to: the one login recorded beside the session, else the config
    // url. --url and STUDIO_OP_URL may only repeat it. Login records its origin, so it signs in only to the config url.
    const configuredOrigin = originOf(config.url ?? DEFAULT_URL);
    if (credential) credential.origin = credential.origin ? originOf(credential.origin) : configuredOrigin;
    const origin = credential?.origin ?? (name === 'login' ? configuredOrigin : null);
    let client = null;
    let clientError = null;
    try {
      client = new StudioClient({ url, credential, clientId: config.clientId ?? 'local-default', anonymous: !!command.anonymous, configDir,
        origin, notify: text => output.note(text), waitForApproval: !!options.wait });
    }
    catch (error) {
      // auth status reports a missing or misplaced credential instead of failing on it.
      if (!command.local) throw error;
      clientError = error;
    }
    const ctx = { client, clientError, output, home, configDir, config, url, credential };
    const result = await command.run(ctx, positionals, options);
    if (result.streamed) return result.exitCode ?? EXIT.OK;
    output.result(name, result.data ?? {}, result.text, result.ok ?? true);
    return result.exitCode ?? EXIT.OK;
  } catch (error) {
    if (error instanceof CredentialError) {
      output.error(name, { code: error.code, message: error.message, exitCode: EXIT.CREDENTIAL },
        name === 'auth status' && error.credential ? { credential: error.credential } : {});
      return EXIT.CREDENTIAL;
    }
    if (error instanceof OperationError) {
      const protocol = COMMANDS[name]?.taskProtocol && !(name === 'watch' && ['--decisions', '--session', '--from-start', '--after', '--take-over'].some(flag => argv.includes(flag)));
      if (protocol && (error.status || error.code === 'accept-refused' || error.exitCode === EXIT.NOT_FOUND))
        error.exitCode = error.status === 404 || error.exitCode === EXIT.NOT_FOUND ? 3 : 4;
      const extra = error.status ? { status: error.status, answer: error.body } : (error.body ?? {});
      if (COMMANDS[name]?.taskProtocol) {
        const detail = error.body?.detailText ?? [error.body?.message, error.body?.error, error.body?.reason, error.body ? JSON.stringify(error.body) : error.message].filter(Boolean).join('\n');
        output.note(detail);
      }
      output.error(name, error, extra);
      return error.exitCode;
    }
    output.error(name, { code: 'failure', message: error?.message ?? String(error), exitCode: EXIT.FAILURE });
    return EXIT.FAILURE;
  }
}
