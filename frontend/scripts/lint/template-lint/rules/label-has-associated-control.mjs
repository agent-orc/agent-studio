// Ported from angular-eslint 21.3.1 (@angular-eslint/eslint-plugin-template, MIT License).
// Detection logic and messages are kept identical; autofixes and suggestions are not ported.
import { createRule, getTemplateParserServices, isChildNodeOf } from '../rule-utils.mjs';

const DEFAULT_CONTROL_COMPONENTS = ['input', 'meter', 'output', 'progress', 'select', 'textarea'];
const DEFAULT_LABEL_COMPONENTS = [{ inputs: ['for', 'htmlFor'], selector: 'label' }];

export default createRule({
  meta: {
    type: 'suggestion',
    schema: [
      {
        additionalProperties: false,
        properties: {
          checkIds: { type: 'boolean' },
          controlComponents: { items: { type: 'string' }, type: 'array', uniqueItems: true },
          labelComponents: {
            items: {
              additionalProperties: false,
              properties: { inputs: { items: { type: 'string' }, type: 'array', uniqueItems: true }, selector: { type: 'string' } },
              required: ['selector'],
              type: 'object',
            },
            type: 'array',
            uniqueItems: true,
          },
        },
        type: 'object',
      },
    ],
    messages: { labelHasAssociatedControl: 'A label component must be associated with a form element' },
  },
  defaultOptions: [{ controlComponents: DEFAULT_CONTROL_COMPONENTS, labelComponents: DEFAULT_LABEL_COMPONENTS, checkIds: false }],
  create(context, [{ checkIds, controlComponents, labelComponents }]) {
    const parserServices = getTemplateParserServices(context);
    const allControlComponents = new Set([...DEFAULT_CONTROL_COMPONENTS, ...(controlComponents ?? [])]);
    const labelMap = new Map(DEFAULT_LABEL_COMPONENTS.map((component) => [component.selector, component]));
    // Custom components override defaults with the same selector.
    labelComponents?.forEach((component) => labelMap.set(component.selector, component));
    const allLabelComponents = Array.from(labelMap.values());
    let inputItems = [];
    let labelItems = [];
    return {
      Element(node) {
        const tagName = node.name.toLowerCase();
        if (allControlComponents.has(tagName)) inputItems.push(node);
        if (allLabelComponents.find(({ selector }) => selector === tagName)) labelItems.push(node);
      },
      onCodePathEnd() {
        for (const node of labelItems) {
          const element = allLabelComponents.find(({ selector }) => selector === node.name.toLowerCase());
          if (!element) continue;
          const attributesInputs = new Map([...node.attributes, ...node.inputs].map(({ name, value }) => [name, value]));
          const inputValues = (element.inputs?.map((input) => attributesInputs.get(input)) ?? []).filter(
            (value) => value !== undefined && value !== null,
          );
          let hasFor = inputValues.length > 0;
          if (hasFor && checkIds) hasFor = hasControlComponentWithId(inputItems, inputValues[0]);
          if (hasFor || hasControlComponentIn(allControlComponents, node)) continue;
          context.report({ loc: parserServices.convertNodeSourceSpanToLoc(node.sourceSpan), messageId: 'labelHasAssociatedControl' });
        }
        inputItems = [];
        labelItems = [];
      },
    };
  },
});

function hasControlComponentIn(controlComponents, element) {
  return [...controlComponents].some((controlComponent) => isChildNodeOf(element, controlComponent));
}

function hasControlComponentWithId(controlComponents, id) {
  return controlComponents.some((node) => [...node.attributes, ...node.inputs].some((input) => input.name === 'id' && input.value === id));
}
