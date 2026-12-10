// Ported from angular-eslint 21.3.1 (@angular-eslint/eslint-plugin-template, MIT License).
// Detection logic and messages are kept identical; autofixes and suggestions are not ported.
import { PrefixNot } from '@angular/compiler';

import { createRule, ensureTemplateParser } from '../rule-utils.mjs';

export default createRule({
  meta: {
    type: 'suggestion',
    schema: [],
    messages: {
      noNegatedAsync:
        'Async pipe results should not be negated. Use `(observable | async) === false`, `(observable | async) === null`, or `(observable | async) === undefined` to check its value instead',
      noNegatedValueForAsync: 'Values used with the async pipe should not be negated.',
    },
  },
  create(context) {
    ensureTemplateParser(context);
    const { sourceCode } = context;
    const report = (messageId, { start, end }) =>
      context.report({ messageId, loc: { start: sourceCode.getLocFromIndex(start), end: sourceCode.getLocFromIndex(end) } });
    return {
      'BindingPipe[name="async"]'(bindingPipe) {
        if (bindingPipe.exp instanceof PrefixNot) report('noNegatedValueForAsync', bindingPipe.sourceSpan);
      },
      ':not(PrefixNot) > PrefixNot > BindingPipe[name="async"]'({ parent }) {
        report('noNegatedAsync', parent.sourceSpan);
      },
      ':not(PrefixNot) > PrefixNot > ParenthesizedExpression > BindingPipe[name="async"]'({ parent: { parent } }) {
        report('noNegatedAsync', parent.sourceSpan);
      },
    };
  },
});
