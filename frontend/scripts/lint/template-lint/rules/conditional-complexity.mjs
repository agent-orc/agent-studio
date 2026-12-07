// Ported from angular-eslint 21.3.1 (@angular-eslint/eslint-plugin-template, MIT License).
// Detection logic and messages are kept identical; autofixes and suggestions are not ported.
import { Binary, BindingPipe, Conditional, Interpolation, Lexer, Parser } from '@angular/compiler';

import { createRule, ensureTemplateParser, unwrapParenthesizedExpression } from '../rule-utils.mjs';

export default createRule({
  meta: {
    type: 'suggestion',
    schema: [
      { type: 'object', properties: { maxComplexity: { minimum: 1, type: 'number' } }, additionalProperties: false },
    ],
    messages: {
      conditionalComplexity: 'The conditional complexity {{totalComplexity}} exceeds the defined limit {{maxComplexity}}',
    },
  },
  defaultOptions: [{ maxComplexity: 5 }],
  create(context, [{ maxComplexity }]) {
    ensureTemplateParser(context);
    const { sourceCode } = context;
    const report = ({ start, end }, totalComplexity) =>
      context.report({
        loc: { start: sourceCode.getLocFromIndex(start), end: sourceCode.getLocFromIndex(end) },
        messageId: 'conditionalComplexity',
        data: { maxComplexity, totalComplexity },
      });
    return {
      BoundAttribute(node) {
        if (!node.value.source || !node.valueSpan || node.value.ast instanceof Interpolation) return;
        const possibleBinary = extractPossibleBinaryOrConditionalFrom(
          getParser().parseBinding(node.value.source, node.valueSpan, 0).ast,
        );
        const totalComplexity = getTotalComplexity(possibleBinary);
        if (totalComplexity <= maxComplexity) return;
        report(node.value.sourceSpan, totalComplexity);
      },
      Interpolation({ expressions }) {
        for (const expression of expressions) {
          const totalComplexity = getTotalComplexity(expression);
          if (totalComplexity <= maxComplexity) continue;
          report(expression.sourceSpan, totalComplexity);
        }
      },
    };
  },
});

function extractPossibleBinaryOrConditionalFrom(node) {
  const unwrapped = unwrapParenthesizedExpression(node);
  return unwrapped instanceof BindingPipe ? unwrapped.exp : unwrapped;
}

let parser = null;

function getParser() {
  return (parser ??= new Parser(new Lexer()));
}

function isBinaryOrConditional(node) {
  return node instanceof Binary || node instanceof Conditional;
}

function getTotalComplexity(ast) {
  const node = extractPossibleBinaryOrConditionalFrom(ast);
  if (!isBinaryOrConditional(node)) return 0;
  let total = 1;
  if (node instanceof Binary) {
    if (isBinaryOrConditional(unwrapParenthesizedExpression(node.left))) total += getTotalComplexity(node.left);
    if (isBinaryOrConditional(unwrapParenthesizedExpression(node.right))) total += getTotalComplexity(node.right);
  }
  if (node instanceof Conditional) {
    total += getTotalComplexity(node.condition) + getTotalComplexity(node.trueExp) + getTotalComplexity(node.falseExp);
  }
  return total;
}
