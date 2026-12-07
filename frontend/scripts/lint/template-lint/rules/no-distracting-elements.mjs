// Ported from angular-eslint 21.3.1 (@angular-eslint/eslint-plugin-template, MIT License).
// Detection logic and messages are kept identical; autofixes and suggestions are not ported.
import { createRule, getTemplateParserServices } from '../rule-utils.mjs';

export default createRule({
  meta: {
    type: 'suggestion',
    schema: [],
    messages: {
      noDistractingElements: 'Do not use <{{element}}> elements as they can create visual accessibility issues and are deprecated',
    },
  },
  create(context) {
    const parserServices = getTemplateParserServices(context);
    return {
      'Element[name=/^(blink|marquee)$/i]'({ name: element, sourceSpan }) {
        context.report({ loc: parserServices.convertNodeSourceSpanToLoc(sourceSpan), messageId: 'noDistractingElements', data: { element } });
      },
    };
  },
});
