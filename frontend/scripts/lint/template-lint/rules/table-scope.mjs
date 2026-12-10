// Ported from angular-eslint 21.3.1 (@angular-eslint/eslint-plugin-template, MIT License).
// Detection logic and messages are kept identical; autofixes and suggestions are not ported.
import { createRule, getDomElements, getTemplateParserServices, toPattern } from '../rule-utils.mjs';

export default createRule({
  meta: {
    type: 'suggestion',
    schema: [],
    messages: { tableScope: 'The `scope` attribute should only be on the `<th>` element' },
  },
  create(context) {
    const parserServices = getTemplateParserServices(context);
    const domElements = [...getDomElements()].filter((domElement) => domElement !== 'th');
    const domElementsPattern = toPattern([...domElements, ...domElements.map((element) => element.toUpperCase())]);
    return {
      [`Element[name=${domElementsPattern}] > :matches(BoundAttribute, TextAttribute)[name='scope']`]({ sourceSpan }) {
        context.report({ loc: parserServices.convertNodeSourceSpanToLoc(sourceSpan), messageId: 'tableScope' });
      },
    };
  },
});
