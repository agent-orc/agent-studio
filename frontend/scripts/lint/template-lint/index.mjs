// Angular template checker of the frontend lint chain (AGT-4754). Oxlint does
// not lint Angular templates, so this runs the angular-eslint template rules
// (ported in ./rules) on every `.html` file and every inline
// `@Component({ template })` under the given paths, with ESLint's semantics
// for locations, disable comments and unused-directive warnings.
import fs from 'node:fs';
import path from 'node:path';

import defaultConfig, { PLUGIN_PREFIX, plugin } from './config.mjs';
import { lintText } from './engine.mjs';
import { extractInlineTemplates, mapInlineMessage } from './inline-templates.mjs';

export const DEFAULT_PATHS = ['src', 'projects/studio-ui', 'projects/studio-ui-catalogue'];

const SKIPPED_DIRECTORIES = new Set(['node_modules', '.git']);

// Every rule name of @angular-eslint/eslint-plugin-template 21.3.1. A disable
// comment may name any of them (or a core rule); other names are reported as
// unknown, as ESLint did for `*.html` files.
const KNOWN_TEMPLATE_RULES = new Set([
  'alt-text', 'attributes-order', 'banana-in-box', 'button-has-type', 'click-events-have-key-events',
  'conditional-complexity', 'cyclomatic-complexity', 'elements-content', 'eqeqeq', 'i18n',
  'interactive-supports-focus', 'label-has-associated-control', 'mouse-events-have-key-events', 'no-any',
  'no-autofocus', 'no-call-expression', 'no-distracting-elements', 'no-duplicate-attributes',
  'no-empty-control-flow', 'no-inline-styles', 'no-interpolation-in-attributes', 'no-negated-async',
  'no-nested-tags', 'no-non-null-assertion', 'no-positive-tabindex', 'prefer-at-else', 'prefer-at-empty',
  'prefer-built-in-pipes', 'prefer-class-binding', 'prefer-contextual-for-variables', 'prefer-control-flow',
  'prefer-ngsrc', 'prefer-self-closing-tags', 'prefer-static-string-properties', 'prefer-template-literal',
  'role-has-required-aria', 'table-scope', 'use-track-by-function', 'valid-aria',
]);

function isKnownRule(ruleId) {
  if (ruleId.startsWith(PLUGIN_PREFIX)) return KNOWN_TEMPLATE_RULES.has(ruleId.slice(PLUGIN_PREFIX.length));
  return !ruleId.includes('/');
}

const SEVERITIES = { off: 0, warn: 1, error: 2, 0: 0, 1: 1, 2: 2 };

function resolveRules(config) {
  return Object.entries(config.rules).flatMap(([ruleId, entry]) => {
    const [level, ...options] = Array.isArray(entry) ? entry : [entry];
    const severity = SEVERITIES[level];
    if (severity === undefined) throw new Error(`Invalid severity ${JSON.stringify(level)} for ${ruleId}`);
    if (severity === 0) return [];
    const rule = ruleId.startsWith(PLUGIN_PREFIX) ? plugin[ruleId.slice(PLUGIN_PREFIX.length)] : undefined;
    if (!rule) throw new Error(`Unknown template rule ${ruleId}`);
    return [{ ruleId, rule, severity, options }];
  });
}

function collectFiles(target, files) {
  let stat;
  try {
    stat = fs.statSync(target);
  } catch {
    return;
  }
  if (stat.isFile()) {
    if (target.endsWith('.html') || target.endsWith('.ts')) files.push(target);
    return;
  }
  for (const entry of fs.readdirSync(target, { withFileTypes: true })) {
    if (entry.isDirectory() && SKIPPED_DIRECTORIES.has(entry.name)) continue;
    collectFiles(path.join(target, entry.name), files);
  }
}

function readSource(file) {
  const text = fs.readFileSync(file, 'utf8');
  return text.charCodeAt(0) === 0xfeff ? text.slice(1) : text;
}

/**
 * @param {{ cwd?: string, paths?: string[], config?: { rules: object } }} options
 * @returns ESLint json-formatter results for files with findings
 */
export function lintTemplates({ cwd = process.cwd(), paths = DEFAULT_PATHS, config = defaultConfig } = {}) {
  const rules = resolveRules(config);
  const files = [];
  for (const target of paths) collectFiles(path.resolve(cwd, target), files);
  files.sort();

  const results = [];
  for (const filePath of files) {
    let messages;
    if (filePath.endsWith('.html')) {
      messages = lintText(readSource(filePath), filePath, rules, isKnownRule);
    } else {
      messages = extractInlineTemplates(readSource(filePath), filePath).flatMap((template, index) =>
        lintText(template.text, path.join(filePath, `${index}_${template.filename}`), rules, isKnownRule).map((message) =>
          mapInlineMessage(message, template.start),
        ),
      );
    }
    if (messages.length === 0) continue;
    messages.sort((a, b) => a.line - b.line || a.column - b.column);
    results.push({
      filePath,
      messages,
      errorCount: messages.filter((message) => message.severity === 2).length,
      warningCount: messages.filter((message) => message.severity === 1).length,
    });
  }
  return results;
}
