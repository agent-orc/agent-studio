// Runs the frontend lint chain (Oxlint plus the Angular template checker) on a
// directory tree laid out like `frontend/` and returns comparable findings.
// The parity test uses it on the seeded fixtures. The AGT-4754 ESLint
// comparison script (kept in that card's results) used it on the codebase too.
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

import { DEFAULT_PATHS as LINT_PATHS, lintTemplates } from '../template-lint/index.mjs';

export { LINT_PATHS };

export const frontendDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../../..');

/**
 * Copies a fixture tree into a temporary root with the real `.oxlintrc.json`,
 * so the config's per-folder overrides match the fixture paths exactly as
 * they match the real `frontend/` tree.
 */
export function stageFixtureRoot(fixturesDir) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'lint-parity-'));
  fs.cpSync(fixturesDir, root, { recursive: true });
  const config = JSON.parse(fs.readFileSync(path.join(frontendDir, '.oxlintrc.json'), 'utf8'));
  delete config.$schema;
  config.jsPlugins = config.jsPlugins.map((plugin) => path.resolve(frontendDir, plugin));
  fs.writeFileSync(path.join(root, '.oxlintrc.json'), JSON.stringify(config, null, 2));
  return root;
}

export function runOxlint(root, paths = LINT_PATHS) {
  const targets = paths.filter((target) => fs.existsSync(path.join(root, target)));
  const bin = path.join(frontendDir, 'node_modules', 'oxlint', 'bin', 'oxlint');
  const result = spawnSync(process.execPath, [bin, '-c', '.oxlintrc.json', '-f', 'json', ...targets], {
    cwd: root,
    encoding: 'utf8',
    maxBuffer: 256 * 1024 * 1024,
  });
  if (result.status !== 0 && result.status !== 1) {
    throw new Error(`oxlint exited with ${result.status}: ${result.stderr || result.stdout}`);
  }
  const { diagnostics } = JSON.parse(result.stdout);
  return diagnostics.map((diagnostic) => ({
    rule: normalizeOxlintCode(diagnostic.code, diagnostic.message),
    file: toPosix(diagnostic.filename),
    line: diagnostic.labels?.[0]?.span?.line ?? 0,
    severity: diagnostic.severity === 'error' ? 2 : 1,
    message: diagnostic.message,
  }));
}

export function runTemplateLint(root, paths = LINT_PATHS) {
  return fromEslintResults(root, lintTemplates({ cwd: root, paths }));
}

export function runNewChain(root, paths = LINT_PATHS) {
  return sortFindings([...runOxlint(root, paths), ...runTemplateLint(root, paths)]);
}

/** Converts ESLint-format results (also produced by the template checker). */
export function fromEslintResults(root, results) {
  return results.flatMap((result) =>
    result.messages.map((message) => ({
      rule: normalizeEslintRuleId(message.ruleId, message),
      file: toPosix(path.relative(root, result.filePath)),
      line: message.line ?? 0,
      severity: message.severity,
      message: message.message,
    })),
  );
}

// Oxlint reports `eslint(no-empty)`, `typescript(no-explicit-any)` and
// `@angular-eslint(prefer-standalone)`; ESLint reports `no-empty`,
// `@typescript-eslint/no-explicit-any` and `@angular-eslint/prefer-standalone`.
// Both map to the ESLint core name, or the full `@angular-eslint/` name.
export function normalizeOxlintCode(code, message) {
  if (!code) {
    if (/^Unused eslint-disable directive/.test(message)) return 'unused-disable-directive';
    return 'parse-error';
  }
  const match = /^(.+)\((.+)\)$/.exec(code);
  if (!match) return code;
  const [, plugin, rule] = match;
  return plugin === 'eslint' || plugin === 'typescript' || plugin === 'typescript-eslint' ? rule : `${plugin}/${rule}`;
}

export function normalizeEslintRuleId(ruleId, message = {}) {
  if (!ruleId) {
    if (/^Unused eslint-disable directive/.test(message.message ?? '')) return 'unused-disable-directive';
    return 'parse-error';
  }
  return ruleId.replace(/^@typescript-eslint\//, '');
}

export function sortFindings(findings) {
  return [...findings].sort(
    (a, b) =>
      a.file.localeCompare(b.file) ||
      a.line - b.line ||
      a.rule.localeCompare(b.rule) ||
      a.message.localeCompare(b.message),
  );
}

/**
 * The comparison key: rule, file, line and severity for every finding, plus
 * the message for the Angular rules, which keep angular-eslint's wording.
 * Native Oxlint rules word their messages differently from ESLint.
 */
export function comparisonKey(finding) {
  const message = finding.rule.startsWith('@angular-eslint/') ? ` ${finding.message}` : '';
  return `${finding.file}:${finding.line} ${finding.rule} sev${finding.severity}${message}`;
}

export function diffFindings(expected, actual) {
  const remaining = new Map();
  for (const key of expected.map(comparisonKey)) remaining.set(key, (remaining.get(key) ?? 0) + 1);
  const unexpected = [];
  for (const key of actual.map(comparisonKey)) {
    const count = remaining.get(key) ?? 0;
    if (count > 0) remaining.set(key, count - 1);
    else unexpected.push(key);
  }
  const missing = [...remaining].flatMap(([key, count]) => Array(count).fill(key));
  return { missing: missing.sort(), unexpected: unexpected.sort() };
}

function toPosix(file) {
  return file.split(path.sep).join('/');
}
