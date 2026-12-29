/**
 * Static checks for the hard Studio design rules that no other lint covers
 * (AGT-5040). The rules, their ids and the lint that enforces each one live in
 * docs/quality/design/studio-design-rules.md.
 *
 * - DR-1 left accent bars: a left border or a left inset shadow wider than a
 *   1px hairline, or tinted with anything but a neutral border token. The nav
 *   active-item token is the one sanctioned left bar.
 * - DR-7 uppercase: `text-transform: uppercase` outside the documented
 *   micro-label selectors and the `type-label` mixin.
 * - DR-8 self-hosted fonts: no remote font source or font CDN reference.
 * - DR-9 spacing tokens: no raw padding, margin or gap length.
 * - DR-10 reduced motion: a stylesheet that runs a keyframe animation also
 *   carries a `prefers-reduced-motion` block.
 *
 * Existing debt is pinned per file and selector in design-rule-baseline.json
 * and may only shrink, so a new file starts with no exception.
 */
import { readFileSync, writeFileSync } from 'node:fs';
import { execFileSync } from 'node:child_process';
import { relative } from 'node:path';
import { fileURLToPath } from 'node:url';
import scss from 'postcss-scss';
import valueParser from 'postcss-value-parser';
import { root, sourceFiles, styleSources } from './style-inventory.mjs';

export const categories = ['leftAccent', 'uppercase', 'spacing', 'reducedMotion'];
const neutralLine = /^--(?:studio-)?[\w-]*(?:border|line|divider|separator|rule)[\w-]*$/;
const navActiveBar = '--studio-nav-active-bar';
const leftProperties = /^(?:border-left|border-inline-start)(?:-(?:color|width|style))?$/;
const microLabel = /\.studio-label\b|\.studio-metric__label\b/;
const fontHosts = /fonts\.googleapis\.com|fonts\.gstatic\.com|use\.typekit\.net|fonts\.bunny\.net|fonts\.cdnfonts\.com|fast\.fonts\.net/i;
const length = /^(-?(?:\d*\.)?\d+)(px|r?em|%|ch|ex|pt|v[hw]|vmin|vmax)$/i;

const parentSelector = node => {
  for (let current = node.parent; current; current = current.parent) {
    if (current.type === 'rule') return current.selector;
    if (current.type === 'atrule' && current.name === 'mixin') return `@mixin ${current.params}`;
  }
  return ':root';
};
const selectorPath = node => {
  const out = [];
  for (let current = node.parent; current; current = current.parent) {
    if (current.type === 'rule') out.push(current.selector);
    if (current.type === 'atrule' && current.name === 'mixin') out.push(`@mixin ${current.params}`);
  }
  return out.join(' ');
};
const varNames = value => {
  const names = [];
  valueParser(value).walk(node => {
    if (node.type === 'function' && node.value === 'var' && node.nodes[0]?.type === 'word') names.push(node.nodes[0].value);
  });
  return names;
};
const pixels = word => {
  if (/^-?0*\.?0+$/.test(word)) return 0;
  const match = word.match(length);
  if (!match) return undefined;
  const value = Math.abs(Number(match[1]));
  return /r?em/i.test(match[2]) ? value * 16 : value;
};

// A neutral 1px divider between columns is a separator, not an accent stripe.
function stripe(widths, colours, property) {
  if (colours.includes(navActiveBar)) return false;
  if (/-style$/.test(property)) return false;
  const width = Math.max(0, ...widths);
  const tinted = colours.some(name => !neutralLine.test(name));
  if (/-color$/.test(property)) return tinted;
  return width > 1 || (width > 0 && tinted);
}

export function leftAccent(prop, value) {
  if (leftProperties.test(prop)) {
    if (/^(?:none|0|0px|transparent|initial|unset|inherit)$/i.test(value.trim())) return false;
    const words = [];
    valueParser(value).walk(node => { if (node.type === 'word') words.push(node.value); return node.type !== 'function' || node.value === 'calc'; });
    const widths = words.map(pixels).filter(width => width !== undefined);
    const keywordWidth = words.some(word => /^(?:thin|medium|thick)$/i.test(word)) ? 2 : 0;
    const colours = varNames(value);
    const literal = words.some(word => /^#[\da-f]{3,8}$/i.test(word)) || /\b(?:rgba?|hsla?|oklch|color-mix)\(/i.test(value);
    return stripe([...widths, keywordWidth], literal ? [...colours, '--raw'] : colours, prop);
  }
  if (prop !== 'box-shadow') return false;
  return value.split(/,(?![^(]*\))/).some(shadow => {
    const words = shadow.trim().split(/\s+(?![^(]*\))/);
    if (words[0] !== 'inset') return false;
    const [x, y] = words.slice(1, 3).map(pixels);
    if (!(x > 0) || y !== 0) return false;
    const blur = pixels(words[3] ?? '');
    if (blur && blur > 0) return false;
    return stripe([x], varNames(shadow).concat(/#[\da-f]{3,8}\b|\brgba?\(/i.test(shadow) ? ['--raw'] : []), 'border-left');
  });
}

export function rawSpacing(prop, value) {
  if (!/^(?:padding|margin|gap|row-gap|column-gap)(?:-|$)/.test(prop)) return [];
  const out = [];
  valueParser(value).walk(node => {
    if (node.type === 'function' && node.value === 'var') return false;
    if (node.type === 'word' && length.test(node.value) && Number.parseFloat(node.value) !== 0) out.push(node.value);
  });
  return out;
}

export function findings(file, text) {
  const out = [];
  const add = (category, node, literal) => out.push({ file, category, selector: parentSelector(node), property: node.prop ?? `@${node.name}`, literal, line: node.source?.start.line });
  let ast;
  try { ast = scss.parse(text, { from: file }); } catch { return out; }
  let animated, reduced = false;
  ast.walkAtRules(rule => { if (rule.name === 'media' && /prefers-reduced-motion\s*:\s*reduce/.test(rule.params)) reduced = true; });
  ast.walkAtRules(rule => {
    if (rule.name === 'import' && /url\(\s*['"]?https?:|^['"]https?:/i.test(rule.params)) add('remoteFont', rule, rule.params);
  });
  ast.walkDecls(decl => {
    if (leftAccent(decl.prop, decl.value)) add('leftAccent', decl, decl.value);
    if (decl.prop === 'text-transform' && /\buppercase\b/.test(decl.value) && !microLabel.test(selectorPath(decl)) && !/@mixin type-label\b/.test(selectorPath(decl))) {
      add('uppercase', decl, decl.value);
    }
    for (const literal of rawSpacing(decl.prop, decl.value)) add('spacing', decl, literal);
    if (decl.prop === 'src' && decl.parent.type === 'atrule' && decl.parent.name === 'font-face' && /url\(\s*['"]?(?:https?:)?\/\//i.test(decl.value)) add('remoteFont', decl, decl.value);
    if (/^animation(?:-name)?$/.test(decl.prop) && !/^(?:none|initial|unset|inherit)\b/i.test(decl.value.trim())) animated ??= decl;
  });
  if (animated && !reduced) add('reducedMotion', animated, 'no prefers-reduced-motion block');
  return out;
}

export function remoteFontReferences() {
  return sourceFiles().filter(path => /\.(?:html|scss|css|ts|webmanifest|json)$/.test(path) && !/\.spec\./.test(path))
    .flatMap(path => readFileSync(path, 'utf8').split('\n').flatMap((text, index) => fontHosts.test(text)
      ? [{ file: relative(root, path).replaceAll('\\', '/'), category: 'remoteFont', selector: 'reference', property: 'url', literal: text.trim().slice(0, 120), line: index + 1 }]
      : []));
}

export function scan(sources = styleSources()) {
  return sources.flatMap(({ file, text }) => findings(file, text));
}

export function debt(rows) {
  const out = Object.fromEntries(categories.map(category => [category, {}]));
  for (const row of rows.filter(row => categories.includes(row.category))) {
    const key = row.category === 'reducedMotion' || row.category === 'spacing'
      ? row.file
      : JSON.stringify([row.file, row.selector, row.property, row.literal]);
    out[row.category][key] = (out[row.category][key] ?? 0) + 1;
  }
  return out;
}

const exceeding = (current = {}, baseline = {}) => Object.entries(current).filter(([key, count]) => count > (baseline[key] ?? 0))
  .map(([key, count]) => `${key}: ${count} exceeds ${baseline[key] ?? 0}`);

export function check(rows, baseline, references = []) {
  const current = debt(rows);
  const failures = rows.filter(row => row.category === 'remoteFont')
    .map(row => `remoteFont ${row.file}:${row.line}: ${row.literal} (DR-8: fonts are self-hosted)`);
  for (const category of categories) {
    failures.push(...exceeding(current[category], baseline[category]).map(line => `${category} ${line}`));
    for (const previous of references) failures.push(...exceeding(baseline[category], previous[category]).map(line => `${category} baseline grew: ${line}`));
  }
  return [...new Set(failures)];
}

function baselineHistory(file) {
  const git = args => execFileSync('git', args, { cwd: root, encoding: 'utf8', windowsHide: true, stdio: ['ignore', 'pipe', 'ignore'] }).trim();
  // Same history rule as the token baseline: a delivery may not grow the
  // baseline in its own commit, so compare against the parent and merge base.
  const revisions = new Set(['HEAD', 'HEAD^1']);
  for (const branch of ['origin/develop', 'develop']) {
    try { revisions.add(git(['merge-base', 'HEAD', branch])); } catch { /* Optional local ref. */ }
  }
  const references = [];
  for (const revision of revisions) {
    try { references.push(JSON.parse(git(['show', `${revision}:${file}`]))); }
    catch { /* Initial introduction has no historical baseline. */ }
  }
  return references;
}

// Browser findings live in the mocked spec. Share the static lint's history
// check so a new finding cannot be hidden by editing the JSON in the same change.
function panelCounts(pages, legacy = false) {
  const counts = {};
  for (const [page, findings] of Object.entries(pages)) {
    // Older revisions stored page@width and the complete comparison message.
    const scope = legacy ? page.replace(/^[^/]+\//, '') : page;
    for (const finding of findings) {
      const kind = legacy && finding.startsWith('left edge ') ? 'left edge' : finding;
      const key = scope + ' ' + kind;
      counts[key] = (counts[key] ?? 0) + 1;
    }
  }
  return counts;
}

export function panelBaselineGrowth(pages, references) {
  return references.flatMap(previous => {
    const legacy = Object.keys(previous).every(page => !page.includes('/'));
    return exceeding(panelCounts(pages, legacy), panelCounts(previous, legacy))
      .map(line => 'DR-29 baseline grew: ' + line);
  });
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const path = new URL('./design-rule-baseline.json', import.meta.url);
  const baseline = JSON.parse(readFileSync(path, 'utf8'));
  const rows = scan().concat(remoteFontReferences());
  const references = baselineHistory('frontend/scripts/design-rule-baseline.json');
  const failures = check(rows, baseline, references);
  const panels = new URL('../e2e/system/panel-layout-baseline.json', import.meta.url);
  failures.push(...panelBaselineGrowth(JSON.parse(readFileSync(panels, 'utf8')),
    baselineHistory('frontend/e2e/system/panel-layout-baseline.json')));
  if (failures.length) {
    console.error(failures.join('\n'));
    console.error('Design rules: see docs/quality/design/studio-design-rules.md. Use a token or the shared component; do not grow the baseline.');
    process.exitCode = 1;
  } else if (process.argv.includes('--shrink')) {
    writeFileSync(path, JSON.stringify({ reason: baseline.reason, ...debt(rows) }, null, 2) + '\n');
    console.log('Design rule baseline shrunk to current debt.');
  } else {
    const counts = Object.entries(debt(rows)).map(([category, entries]) => `${category} ${Object.values(entries).reduce((sum, count) => sum + count, 0)}`);
    console.log(`Design rules: no new left accent bars, raw spacing, local uppercase, unguarded animations or remote fonts (baseline: ${counts.join(', ')}).`);
  }
}
