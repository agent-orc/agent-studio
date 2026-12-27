import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { GLOBAL_OPTIONS, parseArgs, required, usage } from './args.mjs';
import { COMMANDS as EXISTING_COMMANDS } from './commands.mjs';
import { workingSetCommands } from './working-set.mjs';
import { docCommands } from './doc.mjs';
import { goalCommands, withGoalLinks } from './goals.mjs';
import { routingCommands } from './routing.mjs';
import { roleCommands } from './roles.mjs';
import { teamMemberCommands } from './team-members.mjs';
import { CredentialError, configDirectory, readCredential, readTeamMemberOwnerSession, refuseTokenCarriers } from './credential.mjs';
import { EXIT } from './exit-codes.mjs';
import { Output } from './output.mjs';
import { OperationError, StudioClient, isLoopback } from './studio.mjs';

// AGT-4768: doc set keeps the AGT-4761 field changes and also takes --goal/--clear-goals.
export const COMMANDS = { ...EXISTING_COMMANDS, ...workingSetCommands(EXISTING_COMMANDS), ...routingCommands,
  ...docCommands, ...roleCommands, ...goalCommands, ...teamMemberCommands,
  'doc set': withGoalLinks(docCommands['doc set']) };

export const VERSION = '1.0.0';
export const CONFIG_FILE = 'studio-op.json';
export const DEFAULT_URL = 'http://127.0.0.1:5031';
const CONFIG_KEYS = new Set(['url', 'credential', 'clientId', 'hardwareDeviceKeys', 'tokenFile', 'profile']);
/** AGT-5031: environment variables a profile refuses, because they would replace its credential or origin. */
export const PROFILE_AMBIENT_OVERRIDES = ['STUDIO_OP_TOKEN', 'AGENT_STUDIO_API_TOKEN', 'STUDIO_OP_URL'];
const GROUPS = { auth: ['status'], deploy: ['plan'], doc: ['new', 'publish', 'set', 'move', 'delete', 'list', 'show', 'board'], goal: ['new', 'list', 'show', 'set', 'move', 'continue'], host: ['drain', 'status', 'resume', 'set', 'reprobe'], log: ['append'], magazine: ['publish'], 'post-merge': ['lift-stop', 'run-again'], prompt: ['append'],
  routing: ['drill', 'set-step', 'receipt', 'apply', 'extend', 'undo', 'changes', 'prefer'],
  role: ['list', 'activate', 'pause', 'resume', 'deactivate', 'set'],
  member: ['list', 'show', 'create', 'rename', 'pause', 'resume', 'retire', 'memory', 'decisions', 'log'] };

/** Options that may stand before the command name: the global options and --version. */
const LEADING_OPTIONS = { ...GLOBAL_OPTIONS, version: 'boolean' };

/**
 * Moves the global options written before the command behind it, so
 * `studio-op --json accept AGT-1` parses like `studio-op accept AGT-1 --json`.
 * Any other option before the command is a usage error, never the help text.
 */
function leadingOptions(argv) {
  let index = 0;
  while (index < argv.length && argv[index].startsWith('--') && argv[index] !== '--') {
    const [raw, inline] = argv[index].slice(2).split(/=(.*)/s, 2);
    const kind = LEADING_OPTIONS[raw.replace(/-([a-z])/g, (_, letter) => letter.toUpperCase())];
    if (!kind)
      throw usage('unknown-option', `Unknown option --${raw} before the command. Write command options after the command, for example studio-op accept AGT-1 --json.`);
    index += kind === 'string' && inline === undefined ? 2 : 1;
  }
  return { leading: argv.slice(0, index), tail: argv.slice(index) };
}

/** Splits argv into the command name and its arguments. */
function commandOf(argv) {
  const { leading, tail } = leadingOptions(argv);
  const deprecated = tail[0] === 'persona';
  const { name, rest } = commandName(deprecated ? ['member', ...tail.slice(1)] : tail);
  return { name, deprecated, rest: [...rest, ...leading.filter(option => option !== '--version')] };
}

function commandName(argv) {
  const [first, second, third] = argv;
  if (!first || first.startsWith('--')) return { name: null, rest: argv };
  if (GROUPS[first]) {
    if (first === 'goal' && (second === 'milestone' || second === 'journal') && third)
      return { name: `goal ${second} ${third}`, rest: argv.slice(3) };
    if (first === 'member' && second === 'memory' && ['forget', 'promote'].includes(third))
      return { name: `member memory ${third}`, rest: argv.slice(3) };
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

function readConfig(file, explicit) {
  let text;
  try { text = fs.readFileSync(file, 'utf8'); }
  catch (error) {
    if (error.code === 'ENOENT' && !explicit) return {};
    throw usage('config-unreadable', `Cannot read ${file} (${error.code}).`);
  }
  let config;
  try { config = JSON.parse(text); } catch { throw usage('config-invalid', `${file} is not valid JSON.`); }
  if (!config || typeof config !== 'object' || Array.isArray(config)) throw usage('config-invalid', `${file} must hold a JSON object.`);
  const unknown = Object.keys(config).filter(key => !CONFIG_KEYS.has(key));
  if (unknown.length > 0)
    throw usage('config-invalid', `${file} has unknown keys: ${unknown.join(', ')}. Allowed: ${[...CONFIG_KEYS].join(', ')}. A token never goes into this file.`);
  for (const key of ['url', 'credential', 'clientId', 'tokenFile', 'profile'])
    if (config[key] !== undefined && (typeof config[key] !== 'string' || !config[key].trim()))
      throw usage('config-invalid', `The config key ${key} must be a nonempty string.`);
  if (config.tokenFile) config.tokenFile = path.resolve(path.dirname(file), config.tokenFile);
  return config;
}

/**
 * AGT-5031 (AGT-4893 D8): a config with "profile" is one explicit installation
 * profile, for example AGT-DEV or AGT-PROD. It names its own HTTPS origin, client
 * id and owner-only credential file, and nothing from the environment or the
 * command line may replace the credential or the origin.
 */
export function enforceProfile({ config, configFile, env, options }) {
  const where = `${configFile} (profile ${config.profile})`;
  if (!/^[a-z0-9][a-z0-9-]{0,62}$/.test(config.profile))
    throw usage('config-invalid', `${configFile}: profile must be lowercase letters, digits and hyphens, for example agt-dev.`);
  const missing = ['url', 'clientId'].filter(key => config[key] === undefined);
  if (config.tokenFile === undefined && config.credential === undefined) missing.push('tokenFile');
  if (missing.length > 0)
    throw usage('config-invalid', `${where} must name ${missing.join(', ')}. A profile never falls back to defaults.`);
  let parsed;
  try { parsed = new URL(config.url); } catch { throw usage('config-invalid', `${where}: url is not a URL.`); }
  if (parsed.protocol !== 'https:' && !isLoopback(parsed.hostname))
    throw usage('config-invalid', `${where}: url must be an HTTPS origin.`);
  if (config.clientId === 'local-default')
    throw usage('config-invalid', `${where}: clientId must name this profile, not local-default.`);
  const ambient = PROFILE_AMBIENT_OVERRIDES.filter(name => env[name] !== undefined && env[name] !== '');
  if (options.tokenFile) ambient.push('--token-file');
  if (ambient.length > 0)
    throw new CredentialError('profile-ambient-override',
      `${where} refuses ${ambient.join(', ')}: a profile uses only its own origin and credential file. `
      + `Unset them (for example env -u STUDIO_OP_TOKEN -u AGENT_STUDIO_API_TOKEN -u STUDIO_OP_URL studio-op ...).`);
}

export function helpText() {
  const width = Math.max(...Object.keys(COMMANDS).map(name => name.length));
  return [
    `studio-op ${VERSION}: operate Agent Studio from a coding-agent CLI or a terminal.`,
    '',
    'Usage: studio-op <command> [arguments] [--json] [--url <studio url>] [--config <file>] [--token-file <file>]',
    '       The global options may also stand before the command. studio-op --version prints the version.',
    '',
    ...Object.entries(COMMANDS).map(([name, command]) => `  studio-op ${name.padEnd(width)}  ${command.summary}`),
    '',
    'Token: STUDIO_OP_TOKEN, AGENT_STUDIO_API_TOKEN, --token-file <path>, or the default owner-only file.',
    'or operator-session when studio-op.json sets "credential": "operator-session".',
    'studio-op login writes operator-session after the Owner confirms the sign-in in Studio.',
    'Origin: "url" in studio-op.json (or --config <path>); --url and STUDIO_OP_URL may only repeat it.',
    'Profile: a config with "profile" refuses STUDIO_OP_TOKEN, AGENT_STUDIO_API_TOKEN, STUDIO_OP_URL and --token-file.',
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
  stderr = process.stderr, stdin = process.stdin } = {}) {
  const output = new Output({ stdout, stderr, json: argv.includes('--json') });
  for (const token of [env.STUDIO_OP_TOKEN, env.AGENT_STUDIO_API_TOKEN]) if (token) output.protect(token);
  let name = null;
  try {
    // Reject secret arguments and unexpected credential carriers before making requests.
    refuseTokenCarriers({ env, argv });
    const parsed = commandOf(argv);
    name = parsed.name;
    if (parsed.deprecated) output.note('studio-op persona is deprecated. Use studio-op member.');
    const rest = parsed.rest;
    // With --json, the version and help texts are one JSON document as well (AGT-4783).
    if (argv.includes('--version')) {
      output.result('version', { version: VERSION }, VERSION);
      return EXIT.OK;
    }
    if (!name || name === 'help' || (argv.includes('--help') && !COMMANDS[name])) {
      output.result('help', { help: helpText() }, helpText());
      return name && name !== 'help' && !argv.includes('--help') ? EXIT.USAGE : EXIT.OK;
    }
    const command = COMMANDS[name];
    if (!command) throw usage('unknown-command', `Unknown command "${name}". Run studio-op --help.`);
    const { positionals, options } = parseArgs(rest, command.spec);
    if (options.help) {
      output.result(name, { summary: command.summary }, `studio-op ${name}: ${command.summary}`);
      return EXIT.OK;
    }

    const configDir = configDirectory(home);
    const explicitConfig = options.config ?? env.STUDIO_OP_CONFIG;
    const configFile = explicitConfig ? path.resolve(explicitConfig) : path.join(configDir, CONFIG_FILE);
    const fileConfig = readConfig(configFile, Boolean(explicitConfig));
    if (fileConfig.profile !== undefined) enforceProfile({ config: fileConfig, configFile, env, options });
    const config = { ...fileConfig,
      ...(options.tokenFile ? { tokenFile: path.resolve(options.tokenFile) } : {}) };
    const url = options.url ?? env.STUDIO_OP_URL ?? config.url ?? DEFAULT_URL;
    // `login` signs in without a credential; it never reads or sends the token file.
    const envToken = env.STUDIO_OP_TOKEN ?? env.AGENT_STUDIO_API_TOKEN;
    if (envToken) output.protect(envToken);
    if (envToken !== undefined && (!envToken.trim() || /\s/.test(envToken.trim())))
      throw new CredentialError('token-environment-invalid', 'The token environment variable must hold one nonempty token.');
    const credential = options.ownerSessionFile !== undefined
      ? readTeamMemberOwnerSession(home, required(options, 'ownerSessionFile', 'owner-session-file'))
      : command.anonymous ? null : options.tokenFile
      ? readCredential({ home, config })
      : envToken ? { token: envToken.trim(), kind: 'api-token', name: 'environment' } : readCredential({ home, config });
    if (credential) output.protect(credential.token);
    if (credential?.csrf) output.protect(credential.csrf);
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
    // login needs to know which credential sources would outrank the session it writes.
    const ctx = { client, clientError, output, stdin, home, configDir, configFile, config, configuredOrigin, url, credential,
      tokenOverride: options.tokenFile ? '--token-file' : envToken !== undefined
        ? (env.STUDIO_OP_TOKEN !== undefined ? 'STUDIO_OP_TOKEN' : 'AGENT_STUDIO_API_TOKEN') : null };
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
      // Every command uses the one table in exit-codes.mjs (AGT-4734); the board commands no
      // longer fold a 404 into 3 and every other refusal into 4.
      const extra = error.status ? { status: error.status, answer: error.body } : (error.body ?? {});
      if (COMMANDS[name]?.taskProtocol) {
        // stderr gets the reason as text. With --json the document on stdout carries the answer, so stderr never
        // repeats it as a second JSON document (AGT-4783: create --json looked like two documents).
        const reasons = [error.body?.message, error.body?.error, error.body?.reason].filter(value => typeof value === 'string' && value);
        const detail = error.body?.detailText ?? (output.json
          ? [...reasons, ...(reasons.length ? [] : [error.message])]
          : [...reasons, error.body ? JSON.stringify(error.body) : error.message]).join('\n');
        output.note(detail);
      }
      output.error(name, error, extra);
      return error.exitCode;
    }
    output.error(name, { code: 'failure', message: error?.message ?? String(error), exitCode: EXIT.FAILURE });
    return EXIT.FAILURE;
  }
}
