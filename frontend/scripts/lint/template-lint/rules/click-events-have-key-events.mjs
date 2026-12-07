// Ported from angular-eslint 21.3.1 (@angular-eslint/eslint-plugin-template, MIT License).
// Detection logic and messages are kept identical; autofixes and suggestions are not ported.
import {
  createRule,
  getAttributeValue,
  getDomElements,
  getTemplateParserServices,
  isHiddenFromScreenReader,
  isInherentlyInteractiveElement,
  isPresentationRole,
} from '../rule-utils.mjs';

export default createRule({
  meta: {
    type: 'suggestion',
    schema: [
      {
        type: 'object',
        properties: { ignoreWithDirectives: { type: 'array', items: { type: 'string' }, uniqueItems: true, default: [] } },
        additionalProperties: false,
      },
    ],
    messages: {
      clickEventsHaveKeyEvents: 'click must be accompanied by either keyup, keydown or keypress event for accessibility.',
    },
  },
  defaultOptions: [{ ignoreWithDirectives: [] }],
  create(context, [{ ignoreWithDirectives }]) {
    return {
      Element(node) {
        if (!getDomElements().has(node.name.toLowerCase())) return;
        if (
          isIgnored(ignoreWithDirectives, node) ||
          isPresentationRole(node) ||
          isHiddenFromScreenReader(node) ||
          isInherentlyInteractiveElement(node)
        ) {
          return;
        }
        // A non-interactive element with an interactive role is fine too.
        if (getAttributeValue(node, 'role') === 'button') return;
        let hasClick = false;
        let hasKeyEvent = false;
        for (const output of node.outputs) {
          hasClick = hasClick || output.name === 'click';
          hasKeyEvent =
            hasKeyEvent || output.name.startsWith('keyup') || output.name.startsWith('keydown') || output.name.startsWith('keypress');
        }
        if (!hasClick || hasKeyEvent) return;
        const parserServices = getTemplateParserServices(context);
        context.report({ loc: parserServices.convertNodeSourceSpanToLoc(node.sourceSpan), messageId: 'clickEventsHaveKeyEvents' });
      },
    };
  },
});

function isIgnored(ignoreWithDirectives, { inputs, attributes }) {
  if (!ignoreWithDirectives || ignoreWithDirectives.length === 0) return false;
  return inputs.some(({ name }) => ignoreWithDirectives.includes(name)) || attributes.some(({ name }) => ignoreWithDirectives.includes(name));
}
