// Ported from angular-eslint 21.3.1 (@angular-eslint/eslint-plugin-template, MIT License).
// Detection logic and messages are kept identical; autofixes and suggestions are not ported.
import { createRule, ensureTemplateParser, isLiteralPrimitive } from '../rule-utils.mjs';

export default createRule({
  meta: {
    type: 'suggestion',
    schema: [
      {
        type: 'object',
        properties: { allowNullOrUndefined: { type: 'boolean', default: false } },
        additionalProperties: false,
      },
    ],
    messages: { eqeqeq: 'Expected `{{expectedOperation}}` but received `{{actualOperation}}`' },
  },
  defaultOptions: [{ allowNullOrUndefined: false }],
  create(context, [{ allowNullOrUndefined }]) {
    ensureTemplateParser(context);
    const { sourceCode } = context;
    return {
      'Binary[operation=/^(==|!=)$/]'(node) {
        const { left, operation, right, sourceSpan: { start, end } } = node;
        if (allowNullOrUndefined && (isNilValue(left) || isNilValue(right))) return;
        context.report({
          loc: { start: sourceCode.getLocFromIndex(start), end: sourceCode.getLocFromIndex(end) },
          messageId: 'eqeqeq',
          data: { actualOperation: operation, expectedOperation: `${operation}=` },
        });
      },
    };
  },
});

function isNilValue(ast) {
  return isLiteralPrimitive(ast) && (ast.value === null || ast.value === undefined);
}
