// Ported from angular-eslint 21.3.1 (@angular-eslint/eslint-plugin-template, MIT License).
// Detection logic and messages are kept identical; autofixes and suggestions are not ported.
import { createRule, getTemplateParserServices } from '../rule-utils.mjs';

export default createRule({
  meta: {
    type: 'suggestion',
    schema: [],
    messages: { preferControlFlow: 'Use built-in control flow instead of directive {{name}}.' },
  },
  create(context) {
    const parserServices = getTemplateParserServices(context);
    return {
      'BoundAttribute[name=/^(ngForOf|ngIf|ngSwitch)$/]'({ sourceSpan, name }) {
        context.report({ messageId: 'preferControlFlow', loc: parserServices.convertNodeSourceSpanToLoc(sourceSpan), data: { name } });
      },
    };
  },
});
