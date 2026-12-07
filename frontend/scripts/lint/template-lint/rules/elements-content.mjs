// Ported from angular-eslint 21.3.1 (@angular-eslint/eslint-plugin-template, MIT License).
// Detection logic and messages are kept identical; autofixes and suggestions are not ported.
import { createRule, getTemplateParserServices, isHiddenFromScreenReader } from '../rule-utils.mjs';

const DEFAULT_SAFELIST_ATTRIBUTES = ['aria-label', 'innerHtml', 'innerHTML', 'innerText', 'outerHTML', 'textContent', 'title'];

export default createRule({
  meta: {
    type: 'suggestion',
    schema: [
      {
        additionalProperties: false,
        properties: { allowList: { items: { type: 'string' }, type: 'array', uniqueItems: true } },
        type: 'object',
      },
    ],
    messages: { elementsContent: '<{{element}}> should have content' },
  },
  defaultOptions: [{ allowList: DEFAULT_SAFELIST_ATTRIBUTES }],
  create(context, [{ allowList }]) {
    const parserServices = getTemplateParserServices(context);
    return {
      'Element[name=/^(a|button|h1|h2|h3|h4|h5|h6)$/i][children.length=0]'(node) {
        if (isHiddenFromScreenReader(node)) return;
        const { attributes, inputs, name: element, sourceSpan } = node;
        const safelist = new Set([...DEFAULT_SAFELIST_ATTRIBUTES, ...(allowList ?? [])]);
        if ([...attributes, ...inputs].some(({ name }) => safelist.has(name))) return;
        context.report({ loc: parserServices.convertNodeSourceSpanToLoc(sourceSpan), messageId: 'elementsContent', data: { element } });
      },
    };
  },
});
