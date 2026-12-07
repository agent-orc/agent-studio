// Lints one Angular template text the way ESLint 10 ran the angular-eslint
// template rules: the same traversal order, `esquery` selector matching,
// `context` surface, message interpolation, locations, disable directives
// and unused-directive reports. Rules keep the ESLint rule shape
// (`meta`, `create(context)`).
import esquery from 'esquery';

import { applyDisableDirectives, getDisableDirectives } from './directives.mjs';
import { TemplateParseError, getFallbackVisitorKeys, parseForESLint } from './parser.mjs';

const LINEBREAK = /\r\n|[\r\n\u2028\u2029]/gu;

/**
 * @param {string} text template source
 * @param {string} filename reported to rules as `context.filename`
 * @param {Array<{ ruleId: string, rule: object, severity: 1 | 2, options: unknown[] }>} rules enabled rules
 * @param {(ruleId: string) => boolean} isKnownRule whether a directive may name the rule
 */
export function lintText(text, filename, rules, isKnownRule) {
  let parsed;
  try {
    parsed = parseForESLint(text, filename);
  } catch (error) {
    if (!(error instanceof TemplateParseError)) throw error;
    return [
      {
        ruleId: null,
        fatal: true,
        severity: 2,
        message: `Parsing error: ${error.message.replace(/^line \d+:/iu, '').trim()}`,
        line: error.lineNumber,
        column: error.column,
      },
    ];
  }

  const sourceCode = createSourceCode(text, parsed);
  const problems = [];
  const { directives, problems: directiveProblems } = getDisableDirectives(sourceCode, isKnownRule);
  problems.push(...directiveProblems);

  const listeners = new Map();
  for (const { ruleId, rule, severity, options } of rules) {
    const context = createContext({ ruleId, rule, severity, options, filename, sourceCode, problems });
    const ruleListeners = rule.create(context);
    for (const [selector, listener] of Object.entries(ruleListeners)) {
      if (!listeners.has(selector)) listeners.set(selector, []);
      listeners.get(selector).push(listener);
    }
  }
  traverse(parsed.ast, parsed.visitorKeys, listeners);

  problems.sort((a, b) => a.line - b.line || a.column - b.column);
  return applyDisableDirectives({
    sourceCode,
    directives,
    problems,
    configuredRuleIds: new Set(rules.map(({ ruleId }) => ruleId)),
  });
}

function createSourceCode(text, parsed) {
  const lineStartIndices = [0];
  for (const match of text.matchAll(LINEBREAK)) lineStartIndices.push(match.index + match[0].length);
  const lines = text.split(LINEBREAK);
  return {
    text,
    ast: parsed.ast,
    lines,
    parserServices: parsed.services,
    visitorKeys: parsed.visitorKeys,
    getText(node) {
      return node ? text.slice(node.range[0], node.range[1]) : text;
    },
    getAllComments() {
      return parsed.ast.comments;
    },
    getLocFromIndex(index) {
      if (typeof index !== 'number') throw new TypeError('Expected `index` to be a number.');
      if (index < 0 || index > text.length) {
        throw new RangeError(`Index out of range (requested index ${index}, but source text has length ${text.length}).`);
      }
      if (index === text.length) return { line: lines.length, column: lines.at(-1).length };
      const lineNumber =
        index >= lineStartIndices.at(-1) ? lineStartIndices.length : lineStartIndices.findIndex((start) => index < start);
      return { line: lineNumber, column: index - lineStartIndices[lineNumber - 1] };
    },
    getIndexFromLoc(loc) {
      return lineStartIndices[loc.line - 1] + loc.column;
    },
  };
}

function createContext({ ruleId, rule, severity, options, filename, sourceCode, problems }) {
  const messages = rule.meta?.messages ?? {};
  return Object.freeze({
    id: ruleId,
    options,
    filename,
    physicalFilename: filename,
    sourceCode,
    getSourceCode: () => sourceCode,
    report(descriptor) {
      const template = descriptor.messageId ? messages[descriptor.messageId] : descriptor.message;
      if (template === undefined) throw new TypeError(`context.report() called with an unknown messageId '${descriptor.messageId}'.`);
      const loc = descriptor.loc ?? descriptor.node.loc;
      const start = loc.start ?? loc;
      const end = loc.start ? loc.end : null;
      const problem = {
        ruleId,
        severity,
        message: interpolate(template, descriptor.data),
        line: start.line,
        column: start.column + 1,
      };
      if (descriptor.messageId) problem.messageId = descriptor.messageId;
      if (end) {
        problem.endLine = end.line;
        problem.endColumn = end.column + 1;
      }
      problems.push(problem);
    },
  });
}

function interpolate(text, data) {
  if (!data) return text;
  return text.replace(/\{\{([^{}]+)\}\}/gu, (fullMatch, term) => {
    const key = term.trim();
    return key in data ? String(data[key]) : fullMatch;
  });
}

const selectorCache = new Map();

function parseSelector(source) {
  let parsed = selectorCache.get(source);
  if (!parsed) {
    const isExit = source.endsWith(':exit');
    const root = esquery.parse(source.replace(/:exit$/u, ''));
    parsed = { isExit, root, nodeTypes: getNodeTypes(root) };
    selectorCache.set(source, parsed);
  }
  return parsed;
}

// The node types a selector can match, or null for any type (as ESLint's
// selector analysis), so only candidate selectors are tested per node.
function getNodeTypes(selector) {
  switch (selector.type) {
    case 'identifier':
      return [selector.value];
    case 'matches': {
      const types = selector.selectors.map(getNodeTypes);
      return types.every(Boolean) ? [...new Set(types.flat())] : null;
    }
    case 'compound': {
      const types = selector.selectors.map(getNodeTypes).filter(Boolean);
      return types.length ? types.reduce((all, next) => all.filter((type) => next.includes(type))) : null;
    }
    case 'child':
    case 'descendant':
    case 'sibling':
    case 'adjacent':
      return getNodeTypes(selector.right);
    default:
      return null;
  }
}

// Like ESLint, walk the whole tree first (setting `parent`), then replay
// the enter and exit steps against the selectors. The template AST is a
// `Program`, so ESLint runs code path analysis on it: `onCodePathStart`
// before the program is entered and `onCodePathEnd` after it is left. No
// other template node starts a code path.
function traverse(ast, visitorKeys, listeners) {
  const steps = [];
  const walk = (node, parent) => {
    if (node === null || typeof node !== 'object' || typeof node.type !== 'string') return;
    node.parent = parent;
    steps.push({ node, isExit: false });
    for (const key of visitorKeys[node.type] || getFallbackVisitorKeys(node)) {
      const child = node[key];
      if (Array.isArray(child)) child.forEach((item) => walk(item, node));
      else walk(child, node);
    }
    steps.push({ node, isExit: true });
  };
  walk(ast, null);

  const call = (name, ...args) => listeners.get(name)?.forEach((listener) => listener(...args));
  const selectors = [...listeners.keys()]
    .filter((name) => name !== 'onCodePathStart' && name !== 'onCodePathEnd')
    .map((source) => ({ source, ...parseSelector(source) }));
  const options = { visitorKeys, fallback: getFallbackVisitorKeys, matchClass: () => false };
  const ancestry = [];
  const byType = new Map();
  const anyType = [];
  for (const selector of selectors) {
    if (!selector.nodeTypes) {
      anyType.push(selector);
      continue;
    }
    for (const type of selector.nodeTypes) {
      if (!byType.has(type)) byType.set(type, []);
      byType.get(type).push(selector);
    }
  }
  const fire = (node, isExit) => {
    for (const selector of [...(byType.get(node.type) ?? []), ...anyType]) {
      if (selector.isExit === isExit && esquery.matches(node, selector.root, ancestry, options)) call(selector.source, node);
    }
  };

  call('onCodePathStart', {}, ast);
  for (const { node, isExit } of steps) {
    if (isExit) {
      ancestry.shift();
      fire(node, true);
    } else {
      fire(node, false);
      ancestry.unshift(node);
    }
  }
  call('onCodePathEnd', {}, ast);
}
