// Ported from angular-eslint 21.3.1 (@angular-eslint/eslint-plugin-template, MIT License).
// Detection logic and messages are kept identical; autofixes and suggestions are not ported.
import ariaQuery from 'aria-query';

import { createRule, getDomElements, getTemplateParserServices, isSemanticRoleElement, toPattern } from '../rule-utils.mjs';

export default createRule({
  meta: {
    type: 'suggestion',
    schema: [],
    messages: {
      roleHasRequiredAria: 'The {{element}} with role="{{role}}" does not have required ARIA properties: {{missingProps}}',
    },
  },
  create(context) {
    const parserServices = getTemplateParserServices(context);
    const domElements = [...getDomElements()];
    const elementNamePattern = toPattern([...domElements, ...domElements.map((element) => element.toUpperCase())]);
    return {
      [`Element[name=${elementNamePattern}] > TextAttribute[name='role']`](node) {
        const { value: role, sourceSpan } = node;
        const { attributes, inputs, name: element } = node.parent;
        const props = [...attributes, ...inputs];
        const requiredProps = Object.keys(ariaQuery.roles.get(role)?.requiredProps || {});
        if (!requiredProps.length) return;
        if (isSemanticRoleElement(element, role, props)) return;
        const missingProps = requiredProps.filter((requiredProp) => !props.find((prop) => prop.name === requiredProp)).join(', ');
        if (!missingProps) return;
        context.report({
          loc: parserServices.convertNodeSourceSpanToLoc(sourceSpan),
          messageId: 'roleHasRequiredAria',
          data: { element, role, missingProps },
        });
      },
    };
  },
});
