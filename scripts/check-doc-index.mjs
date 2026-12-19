#!/usr/bin/env node

import { execFileSync } from 'node:child_process';
import { readFileSync, readdirSync } from 'node:fs';
import { basename, dirname, join, posix, resolve } from 'node:path';
import { parseArgs } from 'node:util';

const root = resolve(import.meta.dirname, '..');
const baselinePath = 'scripts/doc-index-baseline.txt';
const indexName = /^(?:readme\.md|index\.(?:md|html))$/i;
const markdownName = /\.md$/i;

function* walk(directory) {
  for (const entry of readdirSync(join(root, directory), { withFileTypes: true })) {
    const path = posix.join(directory, entry.name);
    if (entry.isDirectory()) {
      yield path + '/';
      yield* walk(path);
    } else if (entry.isFile()) {
      yield path;
    }
  }
}

function* linkDestinations(source, markdown) {
  const prose = source.replace(/<!--[\s\S]*?-->/g, '');
  if (markdown) {
    // Drop fenced examples and code spans. Keep code spans inside link labels valid.
    const withoutFences = prose.replace(/^ {0,3}(`{3,}|~{3,})[^\n]*\n[\s\S]*?(?:^ {0,3}\1[`~]*[ \t]*\r?$|(?![\s\S]))/gm, '');
    const definitions = new Map();
    const label = (value) => value.trim().replace(/\s+/g, ' ').toLowerCase();
    const body = withoutFences.replace(/^ {0,3}\[([^\]\n]+)\]:[ \t]*(?:<([^>\n]+)>|(\S+))[^\n]*/gm,
      (_, name, angled, plain) => {
        if (!definitions.has(label(name))) definitions.set(label(name), angled ?? plain);
        return '';
      });
    const markup = body.replace(/(`+)[^\n]*?\1/g, 'code');
    const links = /(?<![!\\])\[([^\]\n]+)\](?:\([ \t]*(?:<([^>\n]+)>|((?:[^()\s]|\([^()\s]*\))+))(?:[ \t]+(?:"[^"\n]*"|'[^'\n]*'|\([^()\n]*\)))?[ \t]*\)|\[([^\]\n]*)\]|(?!\())/g;
    for (const [, name, angled, plain, reference] of markup.matchAll(links)) {
      const destination = angled ?? plain ?? definitions.get(label(reference || name));
      if (destination) yield destination;
    }
    yield* htmlDestinations(markup);
  } else {
    yield* htmlDestinations(prose.replace(/<(script|style)\b[^>]*>[\s\S]*?<\/\1\s*>/gi, ''));
  }
}

function* htmlDestinations(source) {
  for (const [, double, single, unquoted] of source.matchAll(/<a\b[^>]*?\shref\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"'=<>\x60]+))/gi)) {
    yield double ?? single ?? unquoted;
  }
}

function targetPath(index, destination) {
  const path = destination.split(/[?#]/, 1)[0].trim();
  if (!path || path.startsWith('//') || /^[a-z][a-z\d+.-]*:/i.test(path)) return null;

  try {
    const decoded = decodeURIComponent(path);
    const target = decoded.startsWith('/') ? decoded.slice(1) : posix.join(posix.dirname(index), decoded);
    return posix.normalize(target).replace(/\/$/, '');
  } catch (error) {
    if (!(error instanceof URIError)) throw error;
    return null;
  }
}

function unlistedPaths() {
  const entries = [...walk('docs')];
  const targets = new Set(entries.map((path) => path.replace(/\/$/, '')));
  const documents = entries.filter((path) => markdownName.test(path));
  const folders = new Set(entries.filter((path) => /^docs\/[^/]+\/$/.test(path)));
  // Use the descriptor that WorkbenchCatalogueService uses to discover Dossiers.
  const listed = new Set([...folders].filter((folder) => entries.includes(`${folder}workbench.json`)));
  for (const index of ['README.md', ...entries.filter((path) => indexName.test(basename(path)) && !path.endsWith('/'))]) {
    const source = readFileSync(join(root, index), 'utf8');
    for (const destination of linkDestinations(source, markdownName.test(index))) {
      const target = targetPath(index, destination);
      if (!targets.has(target) || target === index) continue;
      listed.add(target);
      // An index within the same root folder cannot supply its incoming navigation.
      const [, section] = target.split('/');
      const folder = `docs/${section}/`;
      if (folders.has(folder) && !index.startsWith(folder)) listed.add(folder);
    }
  }

  return [...documents, ...folders].filter((path) => !listed.has(path)).sort();
}

function readBaseline(source) {
  return new Set(source.split(/\r?\n/).filter(Boolean));
}

const git = (...args) => execFileSync('git', args, { cwd: root, encoding: 'utf8', windowsHide: true });

function baselineAt(revision) {
  if (!git('ls-tree', '--name-only', revision, '--', baselinePath).trim()) return null;
  return readBaseline(git('show', `${revision}:${baselinePath}`));
}

function* previousBaselines(base) {
  if (base !== undefined) {
    const revision = git('rev-parse', '--verify', '--end-of-options', `${base}^{tree}`).trim();
    const baseline = baselineAt(revision);
    if (baseline) yield baseline;
    return;
  }

  if (git('rev-parse', '--is-shallow-repository').trim() === 'true') {
    throw new Error('Documentation index history check requires a full Git checkout.');
  }
  // Follow the checked branch, including changes introduced by merges.
  const revisions = git('log', '--first-parent', '--format=%H', '--', baselinePath).trim();
  for (const revision of revisions.split('\n').filter(Boolean)) {
    yield baselineAt(revision) ?? new Set();
  }
}

const { values } = parseArgs({
  options: {
    list: { type: 'boolean' },
    base: { type: 'string' },
  },
});

const findings = unlistedPaths();
if (values.list) {
  for (const path of findings) console.log(path);
} else {
  const baseline = readBaseline(readFileSync(join(root, baselinePath), 'utf8'));
  const previous = [...previousBaselines(values.base)];
  const current = new Set(findings);
  const errors = [
    ...findings.filter((path) => !baseline.has(path)).map((path) => `Unlisted path: ${path}`),
    ...[...baseline].filter((path) => !current.has(path)).map((path) => `Stale baseline entry (remove it): ${path}`),
    ...[...baseline].filter((path) => previous.some((snapshot) => !snapshot.has(path)))
      .map((path) => `Baseline entry added (add an index link): ${path}`),
  ];

  if (errors.length) {
    console.error(['Documentation index check failed:', ...errors].join('\n'));
    process.exitCode = 1;
  } else {
    console.log(`Documentation index check passed (${findings.length} baseline paths).`);
  }
}
