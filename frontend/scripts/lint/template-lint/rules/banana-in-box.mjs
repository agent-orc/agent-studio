// Ported from angular-eslint 21.3.1 (@angular-eslint/eslint-plugin-template, MIT License).
// Detection logic and messages are kept identical; autofixes and suggestions are not ported.
import { createRule, getTemplateParserServices } from '../rule-utils.mjs';

const INVALID_PATTERN = /\[(.*)\]/;

export default createRule({
  meta: {
    type: 'suggestion',
    schema: [],
    messages: { bananaInBox: 'Invalid binding syntax. Use [(expr)] instead' },
  },
  create(context) {
    const parserServices = getTemplateParserServices(context);
    return {
      BoundEvent({ name, sourceSpan }) {
        if (!name.match(INVALID_PATTERN)) return;
        context.report({ messageId: 'bananaInBox', loc: parserServices.convertNodeSourceSpanToLoc(sourceSpan) });
      },
    };
  },
});
