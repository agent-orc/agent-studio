// Angular template parser for the template checker.
// Ported from @angular-eslint/template-parser 21.3.1 (MIT License): the same
// `parseTemplate` options, node types, locations, visitor keys and comment
// tokens, so the ported rules see the AST they were written for. It uses the
// application's own `@angular/compiler` instead of angular-eslint's bundle.
import { HtmlParser, Element as HtmlElement, getHtmlTagDefinition, parseTemplate } from '@angular/compiler';

export const VISITOR_KEYS = {
  ASTWithSource: ['ast'],
  Binary: ['left', 'right'],
  BoundAttribute: ['value'],
  BoundEvent: ['handler'],
  BoundText: ['value'],
  Call: ['receiver', 'args'],
  SafeCall: ['receiver', 'args'],
  Conditional: ['condition', 'trueExp', 'falseExp'],
  Element: ['children', 'inputs', 'outputs', 'attributes'],
  Interpolation: ['expressions'],
  KeyedRead: ['receiver', 'key'],
  NonNullAssert: ['expression'],
  PrefixNot: ['expression'],
  Program: ['templateNodes'],
  PropertyRead: ['receiver'],
  SafePropertyRead: ['receiver'],
  Template: ['templateAttrs', 'children', 'inputs'],
  BindingPipe: ['exp', 'args'],
  DeferredBlock: ['children', 'placeholder', 'loading', 'error', 'triggers', 'prefetchTriggers'],
  DeferredBlockLoading: ['children'],
  DeferredBlockError: ['children'],
  DeferredBlockPlaceholder: ['children'],
  Object: ['when'],
  BoundDeferredTrigger: ['value'],
  IfBlock: ['branches'],
  IfBlockBranch: ['children', 'expression'],
  SwitchBlock: ['groups', 'expression'],
  SwitchBlockCaseGroup: ['cases', 'children'],
  SwitchBlockCase: ['expression'],
  ForLoopBlock: ['children', 'empty', 'expression', 'trackBy'],
  ForLoopBlockEmpty: ['children'],
  Content: ['children'],
  LetDeclaration: ['value'],
  ParenthesizedExpression: ['expression'],
};

export class TemplateParseError extends Error {
  constructor(message, fileName, index, lineNumber, column) {
    super(message);
    this.fileName = fileName;
    this.index = index;
    this.lineNumber = lineNumber;
    this.column = column;
  }
}

/** The fallback visitor keys ESLint uses for node types without explicit keys (eslint-visitor-keys `getKeys`). */
export function getFallbackVisitorKeys(node) {
  return Object.keys(node).filter(
    (key) => key !== 'parent' && key !== 'leadingComments' && key !== 'trailingComments' && key[0] !== '_',
  );
}

export function parseForESLint(code, filePath) {
  const result = parseTemplate(code, filePath, {
    preserveWhitespaces: true,
    preserveLineEndings: true,
    collectCommentNodes: true,
  });
  const ast = {
    type: 'Program',
    comments: convertCommentsToTokens(Array.isArray(result.commentNodes) ? result.commentNodes : []),
    tokens: [],
    range: [0, 0],
    loc: { start: { line: 0, column: 0 }, end: { line: 0, column: 0 } },
    templateNodes: result.nodes,
    value: code,
  };
  Object.defineProperties(ast, {
    body: { value: [], enumerable: false },
    sourceType: { value: 'module', enumerable: false },
  });
  preprocessNode(ast, code);
  const startSourceSpan = getStartSourceSpan(ast);
  const endSourceSpan = getEndSourceSpan(ast);
  if (startSourceSpan && endSourceSpan) {
    ast.range = [startSourceSpan.start.offset, endSourceSpan.end.offset];
    ast.loc = {
      start: convertNodeSourceSpanToLoc(startSourceSpan).start,
      end: convertNodeSourceSpanToLoc(endSourceSpan).end,
    };
  }
  if (result.errors?.length) {
    const [error] = result.errors;
    throw new TemplateParseError(
      error.msg,
      error.span.start.file.url,
      error.span.start.offset,
      error.span.start.line + 1,
      error.span.start.col + 1,
    );
  }
  return {
    ast,
    visitorKeys: VISITOR_KEYS,
    services: { convertNodeSourceSpanToLoc, convertElementSourceSpanToLoc },
  };
}

export function convertNodeSourceSpanToLoc(sourceSpan) {
  return {
    start: { line: sourceSpan.start.line + 1, column: sourceSpan.start.col },
    end: { line: sourceSpan.end.line + 1, column: sourceSpan.end.col },
  };
}

export function convertElementSourceSpanToLoc(context, node) {
  if (node.type !== 'Element') {
    throw new Error('convertElementSourceSpanToLoc is intended to be used only with elements.');
  }
  // The Angular compiler does not set the end span of void elements; the HTML
  // parser does, so look the element up there.
  if (getHtmlTagDefinition(node.name).isVoid) {
    node = findVoidNode(context, node) || node;
  }
  return convertNodeSourceSpanToLoc(node.sourceSpan);
}

let htmlParser = null;

function findVoidNode(context, node) {
  htmlParser ??= new HtmlParser();
  const { rootNodes } = htmlParser.parse(context.sourceCode.getText(), context.filename);
  return lookupVoidNode(rootNodes, node.sourceSpan);
}

function lookupVoidNode(rootNodes, sourceSpan) {
  for (const node of rootNodes) {
    if (node.sourceSpan.start.line === sourceSpan.start.line && node.sourceSpan.start.offset === sourceSpan.start.offset) {
      return node;
    }
    if (node instanceof HtmlElement) {
      const found = lookupVoidNode(node.children, sourceSpan);
      if (found !== null) return found;
    }
  }
  return null;
}

function isNode(node) {
  return node !== null && typeof node === 'object' && typeof node.type === 'string';
}

function preprocessFallbackKeys(node) {
  return Object.keys(node).filter((key) => {
    let value = null;
    return (
      key !== 'comments' &&
      key !== 'leadingComments' &&
      key !== 'loc' &&
      key !== 'parent' &&
      key !== 'range' &&
      key !== 'tokens' &&
      key !== 'trailingComments' &&
      (value = node[key]) !== null &&
      typeof value === 'object' &&
      (typeof value.type === 'string' || Array.isArray(value))
    );
  });
}

// ESLint needs `type` and `loc` on every node: name each node after its
// constructor (Angular uses numeric `type` fields on some nodes) and convert
// its source span.
function preprocessNode(node, sourceCode) {
  const keys = VISITOR_KEYS[node.type] || preprocessFallbackKeys(node);
  if (!node.loc && node.sourceSpan) {
    if (node.sourceSpan.start && typeof node.sourceSpan.start.line === 'number') {
      node.loc = convertNodeSourceSpanToLoc(node.sourceSpan);
    } else if (typeof node.sourceSpan.start === 'number' && sourceCode) {
      node.loc = convertAbsoluteSourceSpanToLoc(sourceCode, node.sourceSpan);
    }
  }
  for (const key of keys) {
    const child = node[key];
    if (child == null) continue;
    const isArray = Array.isArray(child);
    if (child.type !== undefined) child.__originalType = child.type;
    if (!isArray && !child.type) child.type = child.constructor.name;
    if (isArray) {
      for (const item of child) {
        if (item.type !== undefined) item.__originalType = item.type;
        if (!item.type || typeof item.type === 'number') item.type = item.constructor.name;
        if (isNode(item)) preprocessNode(item, sourceCode);
      }
    } else if (isNode(child)) {
      preprocessNode(child, sourceCode);
    }
  }
}

const lineOffsetsCache = new Map();

function getLineOffsets(sourceCode) {
  let offsets = lineOffsetsCache.get(sourceCode);
  if (!offsets) {
    offsets = [0];
    for (let i = 0; i < sourceCode.length; i++) {
      if (sourceCode[i] === '\n') offsets.push(i + 1);
    }
    lineOffsetsCache.clear();
    lineOffsetsCache.set(sourceCode, offsets);
  }
  return offsets;
}

function findLine(lineOffsets, offset, from) {
  let line = from;
  let left = from;
  let right = lineOffsets.length - 1;
  while (left <= right) {
    const mid = Math.floor((left + right) / 2);
    if (lineOffsets[mid] <= offset) {
      line = mid;
      left = mid + 1;
    } else {
      right = mid - 1;
    }
  }
  return line;
}

function convertAbsoluteSourceSpanToLoc(sourceCode, span) {
  const lineOffsets = getLineOffsets(sourceCode);
  const startLine = findLine(lineOffsets, span.start, 0);
  const endLine = findLine(lineOffsets, span.end, startLine);
  return {
    start: { line: startLine + 1, column: span.start - lineOffsets[startLine] },
    end: { line: endLine + 1, column: span.end - lineOffsets[endLine] },
  };
}

function getStartSourceSpan(ast) {
  let start = null;
  for (const node of ast.templateNodes) {
    const span = node.startSourceSpan || node.sourceSpan;
    if (!start || (span && span.start.offset < start.start.offset)) start = span;
  }
  return start;
}

function getEndSourceSpan(ast) {
  let end = null;
  for (const node of ast.templateNodes) {
    const span = node.endSourceSpan || node.sourceSpan;
    if (!end || (span && span.end.offset > end.end.offset)) end = span;
  }
  return end;
}

function convertCommentsToTokens(comments) {
  return comments
    .map((comment) => ({
      // In an HTML context all comments are block comments.
      type: 'Block',
      value: comment.value,
      loc: convertNodeSourceSpanToLoc(comment.sourceSpan),
      range: [comment.sourceSpan.start.offset, comment.sourceSpan.end.offset],
    }))
    .sort((a, b) => a.range[0] - b.range[0]);
}
