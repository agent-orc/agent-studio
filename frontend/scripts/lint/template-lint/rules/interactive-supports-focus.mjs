// Ported from angular-eslint 21.3.1 (@angular-eslint/eslint-plugin-template, MIT License).
// Detection logic and messages are kept identical; autofixes and suggestions are not ported.
import {
  createRule,
  getDomElements,
  getTemplateParserServices,
  isContentEditable,
  isDisabledElement,
  isHiddenFromScreenReader,
  isInherentlyInteractiveElement,
  isNonInteractiveRole,
  isPresentationRole,
} from '../rule-utils.mjs';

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
    messages: { interactiveSupportsFocus: 'Elements with interaction handlers must be focusable.' },
  },
  defaultOptions: [{ allowList: ['form'] }],
  create(context, [{ allowList }]) {
    return {
      Element(node) {
        const elementType = node.name.toLowerCase();
        if (!getDomElements().has(elementType)) return;
        const interactiveOutput = node.outputs.find(
          (output) =>
            output.name === 'click' ||
            output.name.startsWith('keyup') ||
            output.name.startsWith('keydown') ||
            output.name.startsWith('keypress'),
        );
        if (allowList && allowList.length > 0 && allowList.indexOf(elementType) > -1) return;
        // A presentation role signals that the element is not meant to be perceivable.
        if (!interactiveOutput || isDisabledElement(node) || isHiddenFromScreenReader(node) || isPresentationRole(node)) return;
        const tabIndex = [...node.attributes, ...node.inputs].find((attr) => attr.name === 'tabindex');
        if (
          interactiveOutput &&
          !tabIndex &&
          !isInherentlyInteractiveElement(node) &&
          !isNonInteractiveRole(node) &&
          !isContentEditable(node)
        ) {
          const parserServices = getTemplateParserServices(context);
          context.report({ loc: parserServices.convertNodeSourceSpanToLoc(node.sourceSpan), messageId: 'interactiveSupportsFocus' });
        }
      },
    };
  },
});
