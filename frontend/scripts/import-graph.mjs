/**
 * Compiler-resolved import graph of the Angular app (AGT-4998, frontend
 * layering slice F01). Counting follows the Dossier section "Counting method
 * and cycle membership" in docs/frontend-layering/index.html: production
 * TypeScript under src/app, excluding declarations, specs, test files and
 * testing, fixtures and __tests__ directories. Edges come from static imports,
 * type imports, re-exports, import-equals, inline import() types and literal
 * dynamic imports, resolved with the app tsconfig (relative paths, path
 * aliases and directory barrels).
 */
import { readdirSync, statSync, readFileSync } from 'node:fs';
import { join, relative, resolve, sep } from 'node:path';
import { createRequire } from 'node:module';

const require = createRequire(import.meta.url);

/** Edge kinds recorded for every resolved specifier. */
export const EDGE_KINDS = ['import', 'type-import', 're-export', 'import-equals', 'import-type', 'dynamic-import'];

/** Folders directly under src/app that form the legacy shared layer (R5). */
export const LEGACY_SHARED = ['services', 'models', 'components', 'utils', 'pipes', 'directives', 'concept-docs'];

const EXCLUDED_DIRS = new Set(['testing', 'fixtures', '__tests__']);

function loadTypeScript(frontendRoot) {
  try {
    return require(require.resolve('typescript', { paths: [frontendRoot] }));
  } catch {
    return require('typescript');
  }
}

/** True for a path (relative to src/app, forward slashes) the graph counts. */
export function isProductionFile(appRelative) {
  if (!appRelative.endsWith('.ts') || appRelative.endsWith('.d.ts')) return false;
  const name = appRelative.split('/').at(-1);
  if (/\.(spec|test)\.ts$/.test(name)) return false;
  return !appRelative.split('/').slice(0, -1).some((part) => EXCLUDED_DIRS.has(part));
}

function listFiles(dir, base = dir) {
  return readdirSync(dir).flatMap((name) => {
    const file = join(dir, name);
    if (statSync(file).isDirectory()) return listFiles(file, base);
    return [relative(base, file).split(sep).join('/')];
  });
}

/**
 * Classify a path relative to src/app into its layer and graph node.
 * Layers: root, core, domain, feature, legacy-shared, unclassified.
 */
export function classify(appRelative) {
  const parts = appRelative.split('/');
  if (parts.length === 1) return { layer: 'root', area: 'root' };
  const [top, second] = parts;
  if (top === 'features') {
    return parts.length > 2 ? { layer: 'feature', area: `features/${second}`, feature: second } : { layer: 'unclassified', area: top };
  }
  if (top === 'core') return { layer: 'core', area: parts.length > 2 ? `core/${second}` : 'core' };
  if (top === 'domain') return { layer: 'domain', area: parts.length > 2 ? `domain/${second}` : 'domain' };
  if (LEGACY_SHARED.includes(top)) return { layer: 'legacy-shared', area: top };
  return { layer: 'unclassified', area: top };
}

function importKind(ts, node) {
  if (ts.isImportDeclaration(node)) {
    const clause = node.importClause;
    if (!clause) return 'import';
    if (clause.isTypeOnly) return 'type-import';
    const bindings = clause.namedBindings;
    const allTypeNamed = !clause.name && bindings && ts.isNamedImports(bindings)
      && bindings.elements.length > 0 && bindings.elements.every((element) => element.isTypeOnly);
    return allTypeNamed ? 'type-import' : 'import';
  }
  return 're-export';
}

/** Collect every module reference of one source file. */
export function collectReferences(ts, fileName, text) {
  const source = ts.createSourceFile(fileName, text, ts.ScriptTarget.Latest, true, ts.ScriptKind.TS);
  const references = [];
  const add = (node, specifier, kind) => {
    const { line } = source.getLineAndCharacterOfPosition(node.getStart(source));
    references.push({ specifier, kind, line: line + 1 });
  };
  const literal = (node) => node && (ts.isStringLiteral(node) || ts.isNoSubstitutionTemplateLiteral(node));
  const visit = (node) => {
    if ((ts.isImportDeclaration(node) || ts.isExportDeclaration(node)) && node.moduleSpecifier && literal(node.moduleSpecifier)) {
      add(node, node.moduleSpecifier.text, importKind(ts, node));
    } else if (ts.isImportEqualsDeclaration(node) && ts.isExternalModuleReference(node.moduleReference)) {
      const expression = node.moduleReference.expression;
      if (literal(expression)) add(node, expression.text, 'import-equals');
    } else if (ts.isImportTypeNode(node)) {
      const argument = node.argument;
      if (ts.isLiteralTypeNode(argument) && literal(argument.literal)) add(node, argument.literal.text, 'import-type');
    } else if (ts.isCallExpression(node) && node.expression.kind === ts.SyntaxKind.ImportKeyword) {
      const [argument] = node.arguments;
      if (literal(argument)) add(node, argument.text, 'dynamic-import');
      else add(node, null, 'dynamic-import');
    }
    ts.forEachChild(node, visit);
  };
  visit(source);
  return references;
}

function compilerOptions(ts, frontendRoot, tsconfigName) {
  const configPath = resolve(frontendRoot, tsconfigName);
  const parsed = ts.getParsedCommandLineOfConfigFile(configPath, {}, {
    ...ts.sys,
    onUnRecoverableConfigFileDiagnostic: (diagnostic) => {
      throw new Error(ts.flattenDiagnosticMessageText(diagnostic.messageText, '\n'));
    },
  });
  if (!parsed) throw new Error(`Cannot read ${configPath}`);
  return parsed.options;
}

/**
 * Build the file-level import graph.
 * @returns {{ files: string[], edges: object[], unresolved: object[], computed: object[] }}
 *   edges: { source, target, kind, line } with paths relative to src/app.
 */
export function buildFileGraph({ frontendRoot, tsconfig = 'tsconfig.app.json', appDir = 'src/app' }) {
  const ts = loadTypeScript(frontendRoot);
  const options = compilerOptions(ts, frontendRoot, tsconfig);
  const appRoot = resolve(frontendRoot, appDir);
  const files = listFiles(appRoot).filter(isProductionFile).sort();
  const inScope = new Set(files);
  const cache = ts.createModuleResolutionCache(frontendRoot, (name) => name, options);
  const edges = [];
  const unresolved = [];
  const computed = [];
  for (const file of files) {
    const absolute = join(appRoot, file);
    for (const reference of collectReferences(ts, absolute, readFileSync(absolute, 'utf8'))) {
      if (reference.specifier === null) {
        computed.push({ source: file, line: reference.line });
        continue;
      }
      const result = ts.resolveModuleName(reference.specifier, absolute, options, ts.sys, cache).resolvedModule;
      if (!result) {
        // Bare package names without an installed module stay external; an
        // internal-looking specifier that does not resolve must not hide an edge.
        if (reference.specifier.startsWith('.') || reference.specifier.startsWith('/')) {
          unresolved.push({ source: file, specifier: reference.specifier, line: reference.line });
        }
        continue;
      }
      if (result.isExternalLibraryImport) continue;
      const target = relative(appRoot, resolve(result.resolvedFileName)).split(sep).join('/');
      if (target.startsWith('..') || !inScope.has(target)) continue;
      edges.push({ source: file, target, kind: reference.kind, line: reference.line });
    }
  }
  return { files, edges, unresolved, computed };
}

/** Tarjan SCCs of a node -> Set(node) map; returns only components with more than one node. */
export function stronglyConnected(nodes, adjacency) {
  let index = 0;
  const indices = new Map();
  const low = new Map();
  const stack = [];
  const onStack = new Set();
  const components = [];
  const strong = (start) => {
    // Iterative Tarjan to stay safe on deep graphs.
    const work = [[start, [...(adjacency.get(start) ?? [])], 0]];
    indices.set(start, index); low.set(start, index); index += 1; stack.push(start); onStack.add(start);
    while (work.length) {
      const frame = work.at(-1);
      const [node, next] = frame;
      if (frame[2] < next.length) {
        const target = next[frame[2]];
        frame[2] += 1;
        if (!indices.has(target)) {
          indices.set(target, index); low.set(target, index); index += 1; stack.push(target); onStack.add(target);
          work.push([target, [...(adjacency.get(target) ?? [])], 0]);
        } else if (onStack.has(target)) {
          low.set(node, Math.min(low.get(node), indices.get(target)));
        }
        continue;
      }
      work.pop();
      if (work.length) {
        const parent = work.at(-1)[0];
        low.set(parent, Math.min(low.get(parent), low.get(node)));
      }
      if (low.get(node) === indices.get(node)) {
        const component = [];
        let member;
        do { member = stack.pop(); onStack.delete(member); component.push(member); } while (member !== node);
        if (component.length > 1) components.push(component.sort());
      }
    }
  };
  for (const node of nodes) if (!indices.has(node)) strong(node);
  return components.sort((a, b) => b.length - a.length || a[0].localeCompare(b[0]));
}

function projectGraph(edges, project, { includeKinds } = {}) {
  const adjacency = new Map();
  const nodes = new Set();
  for (const edge of edges) {
    if (includeKinds && !includeKinds.includes(edge.kind)) continue;
    const from = project(edge.source);
    const to = project(edge.target);
    if (!from || !to) continue;
    nodes.add(from); nodes.add(to);
    if (from === to) continue;
    if (!adjacency.has(from)) adjacency.set(from, new Set());
    adjacency.get(from).add(to);
  }
  return { nodes, adjacency };
}

function summarizeComponents(components, adjacency) {
  return components.map((members) => {
    const set = new Set(members);
    let internal = 0;
    for (const member of members) for (const target of adjacency.get(member) ?? []) if (set.has(target)) internal += 1;
    return { size: members.length, edges: internal, members };
  });
}

/**
 * Feature-level views of the file graph.
 * direct: feature-folder graph from feature-to-feature edges only (the
 *   Dossier's 51 features / 177 edges view).
 * projected: every app area (feature folder, legacy shared folder, core or
 *   domain capability, root) as one node, so paths through shared layers are
 *   visible; its SCCs are reported with their feature members.
 */
export function analyzeFeatures(graph, { includeKinds } = {}) {
  const features = new Set(graph.files.map((file) => classify(file).feature).filter(Boolean));
  const featureOf = (file) => {
    const feature = classify(file).feature;
    return feature ? feature : null;
  };
  const direct = projectGraph(graph.edges, featureOf, { includeKinds });
  let featureEdges = 0;
  for (const targets of direct.adjacency.values()) featureEdges += targets.size;
  const directSccs = summarizeComponents(stronglyConnected([...features].sort(), direct.adjacency), direct.adjacency);

  const projected = projectGraph(graph.edges, (file) => classify(file).area, { includeKinds });
  const projectedSccs = summarizeComponents(stronglyConnected([...projected.nodes].sort(), projected.adjacency), projected.adjacency)
    .map((component) => ({
      ...component,
      features: component.members.filter((member) => member.startsWith('features/')).length,
    }));
  return { features: features.size, featureEdges, directSccs, projectedSccs, directAdjacency: direct.adjacency };
}
