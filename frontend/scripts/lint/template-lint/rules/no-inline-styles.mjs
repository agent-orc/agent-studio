// Ported from angular-eslint 21.3.1 (@angular-eslint/eslint-plugin-template, MIT License).
// Detection logic and messages are kept identical; autofixes and suggestions are not ported.
import { createRule, getTemplateParserServices } from '../rule-utils.mjs';

export default createRule({
  meta: {
    type: 'suggestion',
    schema: [
      {
        type: 'object',
        properties: {
          allowNgStyle: { type: 'boolean', default: false },
          allowBindToStyle: { type: 'boolean', default: false },
        },
        additionalProperties: false,
      },
    ],
    messages: {
      noInlineStyles: '<{{element}}/> element should not have inline styles via style attribute. Please use classes instead.',
    },
  },
  defaultOptions: [{ allowNgStyle: false, allowBindToStyle: false }],
  create(context, [{ allowNgStyle, allowBindToStyle }]) {
    const parserServices = getTemplateParserServices(context);
    return {
      Element(node) {
        let isInvalid;
        if (!allowNgStyle && !allowBindToStyle) {
          isInvalid = hasStyleAttribute(node) || hasNgStyleAttribute(node) || hasBindingToStyleAttribute(node);
        } else {
          const ngStyle = allowNgStyle ? false : hasNgStyleAttribute(node);
          const bindToStyle = allowBindToStyle ? false : hasBindingToStyleAttribute(node);
          isInvalid = hasStyleAttribute(node) || ngStyle || bindToStyle;
        }
        if (!isInvalid) return;
        context.report({
          loc: parserServices.convertElementSourceSpanToLoc(context, node),
          messageId: 'noInlineStyles',
          data: { element: node.name },
        });
      },
    };
  },
});

/** A `style` attribute or `attr.style` binding. */
function hasStyleAttribute(node) {
  return node.attributes.some(({ name }) => name === 'style') || node.inputs.some(({ name }) => name === 'style');
}

function hasNgStyleAttribute(node) {
  return node.inputs.some(({ name }) => name === 'ngStyle');
}

/** A binding such as `[style.background-color]`. */
function hasBindingToStyleAttribute(node) {
  return node.inputs.some(({ keySpan }) => (keySpan?.details ? keySpan.details.includes('style.') : false));
}
