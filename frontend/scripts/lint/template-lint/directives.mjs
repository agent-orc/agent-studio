// `eslint-disable` / `eslint-enable` / `eslint-disable-line` /
// `eslint-disable-next-line` comments in templates, applied and reported as
// unused exactly like ESLint 10 (lib/linter/apply-disable-directives.js) with
// `reportUnusedDisableDirectives: "warn"`. HTML comments are block comments.

const DIRECTIVES_PATTERN = /^(eslint(?:-env|-enable|-disable(?:(?:-next)?-line)?)?|exported|globals?)(?:\s|$)/u;
const LABEL_PATTERN = /^([a-z]+(?:-[a-z]+)*)(?:\s|$)/u;

function parseDirective(text) {
  const separator = /\s-{2,}\s/u.exec(text);
  const directivePart = separator ? text.slice(0, separator.index).trim() : text.trim();
  const justification = separator ? text.slice(separator.index + separator[0].length).trim() : '';
  const match = LABEL_PATTERN.exec(directivePart);
  if (!match) return undefined;
  return { label: match[1], value: directivePart.slice(match.index + match[1].length).trim(), justification };
}

function parseRuleList(value) {
  const ruleIds = [];
  for (const name of value.split(',')) {
    const ruleId = name.trim().replace(/^(?<quote>['"]?)(?<ruleId>.*)\k<quote>$/su, '$<ruleId>');
    if (ruleId && !ruleIds.includes(ruleId)) ruleIds.push(ruleId);
  }
  return ruleIds;
}

/** Returns the disable directives of a template plus problems found while reading them. */
export function getDisableDirectives(sourceCode, isKnownRule) {
  const problems = [];
  const directives = [];
  for (const comment of sourceCode.getAllComments()) {
    const parsed = parseDirective(comment.value);
    if (!parsed || !DIRECTIVES_PATTERN.test(parsed.label)) continue;
    const { label, value, justification } = parsed;
    if (label === 'eslint-disable-line' && comment.loc.start.line !== comment.loc.end.line) {
      problems.push(lintingProblem({ message: `${label} comment should not span multiple lines.`, loc: comment.loc }));
      continue;
    }
    if (!['eslint-disable', 'eslint-enable', 'eslint-disable-next-line', 'eslint-disable-line'].includes(label)) continue;
    const type = label.slice('eslint-'.length);
    const ruleIds = parseRuleList(value);
    const parentDirective = { node: comment, value, ruleIds };
    for (const ruleId of ruleIds.length ? ruleIds : [null]) {
      if (ruleId !== null && !isKnownRule(ruleId)) {
        problems.push(lintingProblem({ ruleId, message: `Definition for rule '${ruleId}' was not found.`, loc: comment.loc }));
        continue;
      }
      const position = type === 'disable-next-line' ? comment.loc.end : comment.loc.start;
      directives.push({ parentDirective, type, line: position.line, column: position.column + 1, ruleId, justification });
    }
  }
  return { directives, problems };
}

function lintingProblem({ ruleId = null, message, loc }) {
  return {
    ruleId,
    message,
    line: loc.start.line,
    column: loc.start.column + 1,
    endLine: loc.end.line,
    endColumn: loc.end.column + 1,
    severity: 2,
  };
}

const compareLocations = (a, b) => a.line - b.line || a.column - b.column;

function groupByParentDirective(directives) {
  const groups = new Map();
  for (const directive of directives) {
    const { parentDirective } = directive.unprocessedDirective;
    if (!groups.has(parentDirective)) groups.set(parentDirective, []);
    groups.get(parentDirective).push(directive);
  }
  return [...groups.values()];
}

function describeUnused(directives) {
  return groupByParentDirective(directives).flatMap((group) => {
    const { parentDirective } = group[0].unprocessedDirective;
    const remainingRuleIds = new Set(parentDirective.ruleIds);
    for (const directive of group) remainingRuleIds.delete(directive.ruleId);
    if (remainingRuleIds.size) {
      return group.map((directive) => ({
        description: `'${directive.ruleId}'`,
        unprocessedDirective: directive.unprocessedDirective,
      }));
    }
    const ruleIds = group.filter((directive) => directive.ruleId).map((directive) => `'${directive.ruleId}'`);
    return [
      {
        description:
          ruleIds.length <= 2 ? ruleIds.join(' or ') : `${ruleIds.slice(0, -1).join(', ')}, or ${ruleIds.at(-1)}`,
        unprocessedDirective: group[0].unprocessedDirective,
      },
    ];
  });
}

function collectUsedEnableDirectives(directives) {
  const enabledRules = new Map();
  const used = new Set();
  for (let index = directives.length - 1; index >= 0; index--) {
    const directive = directives[index];
    if (directive.type === 'disable') {
      if (enabledRules.size === 0) continue;
      if (directive.ruleId === null) {
        for (const enable of enabledRules.values()) used.add(enable);
        enabledRules.clear();
      } else {
        const enable = enabledRules.get(directive.ruleId) ?? enabledRules.get(null);
        if (enable) used.add(enable);
      }
    } else if (directive.type === 'enable') {
      if (directive.ruleId === null) enabledRules.clear();
      enabledRules.set(directive.ruleId, directive);
    }
  }
  return used;
}

function applyDirectives({ problems, directives }) {
  const usedDisableDirectives = new Set();
  for (const problem of problems) {
    let disabledBy = [];
    for (let index = 0; index < directives.length && compareLocations(directives[index], problem) <= 0; index++) {
      const directive = directives[index];
      if (directive.ruleId !== null && directive.ruleId !== problem.ruleId) continue;
      if (directive.type === 'disable') disabledBy.push(directive);
      else if (directive.type === 'enable') disabledBy = [];
    }
    if (disabledBy.length > 0 && !problem.suppressed) {
      problem.suppressed = true;
      usedDisableDirectives.add(disabledBy.at(-1));
    }
  }
  const unusedDisable = directives.filter((directive) => directive.type === 'disable' && !usedDisableDirectives.has(directive));
  const unusedEnable = new Set(directives.filter((directive) => directive.unprocessedDirective.type === 'enable'));
  if (unusedEnable.size > 0) {
    for (const directive of collectUsedEnableDirectives(directives)) unusedEnable.delete(directive);
  }
  return [...describeUnused(unusedDisable), ...describeUnused([...unusedEnable])].map(({ description, unprocessedDirective }) => {
    const { parentDirective, type, line, column } = unprocessedDirective;
    const message =
      type === 'enable'
        ? description
          ? `Unused eslint-enable directive (no matching eslint-disable directives were found for ${description}).`
          : 'Unused eslint-enable directive (no matching eslint-disable directives were found).'
        : description
          ? `Unused eslint-disable directive (no problems were reported from ${description}).`
          : 'Unused eslint-disable directive (no problems were reported).';
    const { start } = parentDirective.node.loc;
    return {
      ruleId: null,
      message,
      line: type === 'disable-next-line' ? start.line : line,
      column: type === 'disable-next-line' ? start.column + 1 : column,
      severity: 1,
    };
  });
}

/** Drops suppressed problems and adds the unused-directive warnings. */
export function applyDisableDirectives({ directives, problems }) {
  const blockDirectives = directives
    .filter((directive) => directive.type === 'disable' || directive.type === 'enable')
    .map((directive) => ({ ...directive, unprocessedDirective: directive }))
    .sort(compareLocations);
  const lineDirectives = directives
    .flatMap((directive) => {
      if (directive.type !== 'disable-line' && directive.type !== 'disable-next-line') return [];
      const line = directive.type === 'disable-line' ? directive.line : directive.line + 1;
      return [
        { type: 'disable', line, column: 1, ruleId: directive.ruleId, unprocessedDirective: directive },
        { type: 'enable', line: line + 1, column: 0, ruleId: directive.ruleId, unprocessedDirective: directive },
      ];
    })
    .sort(compareLocations);
  const unused = [
    ...applyDirectives({ problems, directives: blockDirectives }),
    ...applyDirectives({ problems, directives: lineDirectives }),
  ];
  return problems
    .filter((problem) => !problem.suppressed)
    .concat(unused)
    .sort(compareLocations)
    .map(({ suppressed, ...problem }) => problem);
}
