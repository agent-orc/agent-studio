// Ported from angular-eslint 21.3.1 (@angular-eslint/eslint-plugin-template, MIT License).
// Detection logic and messages are kept identical; autofixes and suggestions are not ported.
import { createRule, getDomElements, getTemplateParserServices, toPattern } from '../rule-utils.mjs';

export default createRule({
  meta: {
    type: 'suggestion',
    schema: [],
    messages: {
      noAutofocus: 'The `autofocus` attribute should not be used, as it reduces usability and accessibility for users',
    },
  },
  create(context) {
    const parserServices = getTemplateParserServices(context);
    const elementNamePattern = toPattern([...getDomElements()]);
    return {
      [`Element[name=${elementNamePattern}] > :matches(BoundAttribute, TextAttribute)[name="autofocus"]`](node) {
        // Autofocus is allowed on dialog elements and their descendants (MDN accessibility guidance).
        if (isInDialogElement(node)) return;
        context.report({ loc: parserServices.convertNodeSourceSpanToLoc(node.sourceSpan), messageId: 'noAutofocus' });
      },
    };
  },
});

function isInDialogElement(attribute) {
  let current = attribute.parent;
  while (current) {
    if (current.name?.toLowerCase() === 'dialog') return true;
    current = current.parent;
  }
  return false;
}
