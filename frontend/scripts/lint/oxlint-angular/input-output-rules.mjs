// Input, output and query metadata rules ported from angular-eslint 21.3.1
// (MIT License). Rule logic and messages are unchanged; fixes and
// suggestions are not ported.
import { ARIA_ATTRIBUTE_KEYS, NATIVE_EVENT_NAMES } from './dom-names.mjs';
import {
  COMPONENT_OR_DIRECTIVE_CLASS_DECORATOR,
  COMPONENT_OR_DIRECTIVE_SELECTOR_LITERAL,
  INPUTS_METADATA_PROPERTY_LITERAL,
  INPUT_ALIAS,
  OUTPUTS_METADATA_PROPERTY_LITERAL,
  OUTPUT_ALIAS,
  OUTPUT_DECORATOR,
  OUTPUT_PROPERTY_OR_GETTER,
  capitalize,
  createRule,
  getDecoratorPropertyValue,
  getNearestNodeFrom,
  getRawText,
  isIdentifier,
  isLiteral,
  isProperty,
  isPropertyOrMethodDefinition,
  kebabToCamelCase,
  metadataProperty,
  withoutBracketsAndWhitespaces,
} from './utils.mjs';

const INPUT_STYLE_GUIDE_LINK = 'https://angular.dev/guide/components/inputs#choosing-input-names';
const OUTPUT_STYLE_GUIDE_LINK = 'https://angular.dev/guide/components/outputs#choosing-event-names';

// The directive composition API (`hostDirectives`) may rename inputs and outputs.
function isHostDirectivesProperty(node) {
  if (!node || !isProperty(node)) return false;
  return (isLiteral(node.key) && node.key.value === 'hostDirectives') || (isIdentifier(node.key) && node.key.name === 'hostDirectives');
}

const composedName = (selector, propertyName) => `${selector}${capitalize(propertyName)}`;

export const noInputRename = createRule({
  messages: { noInputRename: `Input bindings should not be aliased (${INPUT_STYLE_GUIDE_LINK})` },
  defaultOptions: [{ allowedNames: [] }],
  create(context, [{ allowedNames = [] }]) {
    let selectors = new Set();
    let selectorDirectiveName;
    const isAllowedAriaAlias = (propertyName, aliasName) => ARIA_ATTRIBUTE_KEYS.has(aliasName) && propertyName === kebabToCamelCase(aliasName);
    const isAliasNameAllowed = (propertyName, aliasName) =>
      [...selectors].some(
        (selector) => selector === aliasName || selectorDirectiveName === aliasName || composedName(selector, propertyName) === aliasName,
      );
    return {
      [COMPONENT_OR_DIRECTIVE_SELECTOR_LITERAL](node) {
        const nodeRawText = getRawText(node);
        const bracketMatchResults = nodeRawText.match(/\[(.*?)\]/);
        if (bracketMatchResults) selectorDirectiveName = bracketMatchResults[1];
        selectors = new Set(withoutBracketsAndWhitespaces(nodeRawText).split(','));
      },
      [INPUT_ALIAS](node) {
        const propertyOrMethodDefinition = getNearestNodeFrom(node, isPropertyOrMethodDefinition);
        if (!propertyOrMethodDefinition || !isIdentifier(propertyOrMethodDefinition.key)) return;
        const aliasName = getRawText(node);
        const propertyName = getRawText(propertyOrMethodDefinition.key);
        if (allowedNames.includes(aliasName) || isAllowedAriaAlias(propertyName, aliasName)) return;
        if (aliasName === propertyName || !isAliasNameAllowed(propertyName, aliasName)) {
          context.report({ node, messageId: 'noInputRename' });
        }
      },
      [INPUTS_METADATA_PROPERTY_LITERAL](node) {
        if (isHostDirectivesProperty(node.parent?.parent?.parent?.parent?.parent)) return;
        const [propertyName, aliasName] = withoutBracketsAndWhitespaces(getRawText(node)).split(':');
        if (!aliasName || allowedNames.includes(aliasName) || isAllowedAriaAlias(propertyName, aliasName)) return;
        if (aliasName === propertyName || !isAliasNameAllowed(propertyName, aliasName)) {
          context.report({ node, messageId: 'noInputRename' });
        }
      },
      'ClassDeclaration:exit'() {
        selectors = new Set();
      },
    };
  },
});

export const noOutputRename = createRule({
  messages: { noOutputRename: `Output bindings should not be aliased (${OUTPUT_STYLE_GUIDE_LINK})` },
  create(context) {
    let selectors = new Set();
    const isAliasNameAllowed = (propertyName, aliasName) =>
      [...selectors].some((selector) => selector === aliasName || composedName(selector, propertyName) === aliasName);
    return {
      [COMPONENT_OR_DIRECTIVE_SELECTOR_LITERAL](node) {
        selectors = new Set(withoutBracketsAndWhitespaces(getRawText(node)).split(','));
      },
      [OUTPUT_ALIAS](node) {
        const propertyOrMethodDefinition = getNearestNodeFrom(node, isPropertyOrMethodDefinition);
        if (!propertyOrMethodDefinition || !isIdentifier(propertyOrMethodDefinition.key)) return;
        const aliasName = getRawText(node);
        const propertyName = getRawText(propertyOrMethodDefinition.key);
        if (aliasName === propertyName || !isAliasNameAllowed(propertyName, aliasName)) {
          context.report({ node, messageId: 'noOutputRename' });
        }
      },
      [OUTPUTS_METADATA_PROPERTY_LITERAL](node) {
        if (isHostDirectivesProperty(node.parent?.parent?.parent?.parent?.parent)) return;
        const [propertyName, aliasName] = withoutBracketsAndWhitespaces(getRawText(node)).split(':');
        if (!aliasName) return;
        if (aliasName === propertyName || !isAliasNameAllowed(propertyName, aliasName)) {
          context.report({ node, messageId: 'noOutputRename' });
        }
      },
      'ClassDeclaration:exit'() {
        selectors = new Set();
      },
    };
  },
});

function metadataPropertyRule(propertyName, messageId, message) {
  return createRule({
    messages: { [messageId]: message },
    create(context) {
      return {
        [`${COMPONENT_OR_DIRECTIVE_CLASS_DECORATOR} ${metadataProperty(propertyName)}`](node) {
          if (isHostDirectivesProperty(node.parent?.parent?.parent)) return;
          context.report({ node, messageId });
        },
      };
    },
  });
}

export const noInputsMetadataProperty = metadataPropertyRule(
  'inputs',
  'noInputsMetadataProperty',
  'Use `@Input` rather than the `inputs` metadata property',
);

export const noOutputsMetadataProperty = metadataPropertyRule(
  'outputs',
  'noOutputsMetadataProperty',
  'Use `@Output` rather than the `outputs` metadata property',
);

export const noQueriesMetadataProperty = createRule({
  // angular-eslint's message names `@Output` here; kept verbatim.
  messages: { noQueriesMetadataProperty: 'Use @Output rather than the `queries` metadata property' },
  create(context) {
    return {
      [COMPONENT_OR_DIRECTIVE_CLASS_DECORATOR](node) {
        const propertyExpression = getDecoratorPropertyValue(node, 'queries');
        if (propertyExpression) context.report({ node: propertyExpression.parent, messageId: 'noQueriesMetadataProperty' });
      },
    };
  },
});

const OUTPUT_NAME_SELECTORS = [OUTPUTS_METADATA_PROPERTY_LITERAL, OUTPUT_ALIAS, OUTPUT_PROPERTY_OR_GETTER].join(',');

function outputNameRule(messageId, message, isInvalidName) {
  return createRule({
    messages: { [messageId]: message },
    create(context) {
      return {
        [OUTPUT_NAME_SELECTORS](node) {
          const [propertyName, aliasName] = getRawText(node).replace(/\s/g, '').split(':');
          if (isInvalidName(propertyName) || isInvalidName(aliasName)) context.report({ node, messageId });
        },
      };
    },
  });
}

export const noOutputNative = outputNameRule(
  'noOutputNative',
  'Output bindings, including aliases, should not be named as standard DOM events',
  (name) => NATIVE_EVENT_NAMES.has(name),
);

const outputOnPattern = /^on(([^a-z])|(?=$))/;
export const noOutputOnPrefix = outputNameRule(
  'noOutputOnPrefix',
  `Output bindings, including aliases, should not be named "on", nor prefixed with it (${OUTPUT_STYLE_GUIDE_LINK})`,
  (name) => outputOnPattern.test(name),
);

export const preferOutputEmitterRef = createRule({
  messages: {
    preferOutputEmitterRef: 'Use `OutputEmitterRef` via `output()` for Component and Directive outputs rather than the legacy `@Output()` decorator',
  },
  create(context) {
    return {
      [OUTPUT_DECORATOR]: (node) => context.report({ node, messageId: 'preferOutputEmitterRef' }),
    };
  },
});

export const preferOutputReadonly = createRule({
  messages: { preferOutputReadonly: 'Prefer to declare `{{type}}` as `readonly` since they are not supposed to be reassigned' },
  create(context) {
    const report = (key, type) => context.report({ node: key, messageId: 'preferOutputReadonly', data: { type } });
    return {
      [`PropertyDefinition:not([readonly=true]) > ${OUTPUT_DECORATOR}`]: ({ parent: { key } }) => report(key, '@Output'),
      'PropertyDefinition:not([readonly=true]):matches([typeAnnotation.typeAnnotation.typeName.name=OutputEmitterRef], [value.callee.name=output])': ({ key }) =>
        report(key, 'OutputEmitterRef'),
      'PropertyDefinition:not([readonly=true]):matches([typeAnnotation.typeAnnotation.typeName.name=OutputRef], [value.callee.name=outputFromObservable])': ({ key }) =>
        report(key, 'OutputRef'),
    };
  },
});
