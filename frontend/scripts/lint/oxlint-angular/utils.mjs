// Helpers ported from @angular-eslint/utils 21.3.1 (MIT License), limited to
// what the ported rules use. Behaviour is kept identical to the originals.
import { CssSelector } from '@angular/compiler';

// ESLintUtils.applyDefault: object options are deep-merged over the defaults.
export function applyDefault(defaultOptions, userOptions) {
  const options = JSON.parse(JSON.stringify(defaultOptions));
  if (userOptions == null) return options;
  return options.map((option, index) => {
    const userOption = userOptions[index];
    if (userOption === undefined) return option;
    return isObjectNotArray(userOption) && isObjectNotArray(option) ? deepMerge(option, userOption) : userOption;
  });
}

function isObjectNotArray(value) {
  return typeof value === 'object' && value != null && !Array.isArray(value);
}

function deepMerge(first, second) {
  const keys = new Set([...Object.keys(first), ...Object.keys(second)]);
  return Object.fromEntries(
    [...keys].map((key) => {
      const inFirst = key in first;
      const inSecond = key in second;
      if (inFirst && inSecond) {
        return [key, isObjectNotArray(first[key]) && isObjectNotArray(second[key]) ? deepMerge(first[key], second[key]) : second[key]];
      }
      return [key, inFirst ? first[key] : second[key]];
    }),
  );
}

/** Builds an Oxlint rule from angular-eslint's `create(context, options)` shape. */
export function createRule({ messages, defaultOptions = [], create }) {
  return {
    meta: { messages, schema: false },
    create(context) {
      return create(context, applyDefault(defaultOptions, context.options));
    },
  };
}

// General utilities.
export const arrayify = (value) => (Array.isArray(value) ? value : value ? [value] : []);
export const isNotNullOrUndefined = (input) => input !== null && input !== undefined;
export const kebabToCamelCase = (value) => value.replace(/-[a-zA-Z]/g, ({ 1: letterAfterDash }) => letterAfterDash.toUpperCase());
export const toPattern = (value) => RegExp(`^(${value.join('|')})$`);
export const capitalize = (text) => `${text[0].toUpperCase()}${text.slice(1)}`;
export const withoutBracketsAndWhitespaces = (text) => text.replace(/[[\]\s]/g, '');

export function toHumanReadableText(items) {
  if (items.length === 1) return `"${items[0]}"`;
  return `${items.map((item) => `"${item}"`).slice(0, items.length - 1).join(', ')} or "${[...items].pop()}"`;
}

// Selectors.
export const COMPONENT_OR_DIRECTIVE_CLASS_DECORATOR = 'ClassDeclaration > Decorator[expression.callee.name=/^(Component|Directive)$/]';
export const COMPONENT_CLASS_DECORATOR = 'ClassDeclaration > Decorator[expression.callee.name="Component"]';
export const DIRECTIVE_CLASS_DECORATOR = 'ClassDeclaration > Decorator[expression.callee.name="Directive"]';
export const PIPE_CLASS_DECORATOR = 'ClassDeclaration > Decorator[expression.callee.name="Pipe"]';
export const INJECTABLE_CLASS_DECORATOR = 'ClassDeclaration > Decorator[expression.callee.name="Injectable"]';
export const MODULE_CLASS_DECORATOR = 'ClassDeclaration > Decorator[expression.callee.name="NgModule"]';
export const INPUT_DECORATOR = 'Decorator[expression.callee.name="Input"]';
export const OUTPUT_DECORATOR = 'Decorator[expression.callee.name="Output"]';
const LITERAL_OR_TEMPLATE_ELEMENT = ':matches(Literal, TemplateElement)';
const ALIAS_PROPERTY_VALUE = `ObjectExpression > Property[key.name='alias'] ${LITERAL_OR_TEMPLATE_ELEMENT}`;

export const decoratorDefinition = (decoratorName) => `ClassDeclaration:has(Decorator[expression.callee.name=${decoratorName}])`;
export const metadataProperty = (key) =>
  `Property:matches([key.name=${key}][computed=false], [key.value=${key}], [key.quasis.0.value.raw=${key}])`;
export const methodDefinition = (key) =>
  `MethodDefinition:matches([key.name=${key}][computed=false], [key.value=${key}], [key.quasis.0.value.raw=${key}])`;

const COMPONENT_SELECTOR_LITERAL = `${COMPONENT_CLASS_DECORATOR} ${metadataProperty('selector')} ${LITERAL_OR_TEMPLATE_ELEMENT}`;
const DIRECTIVE_SELECTOR_LITERAL = `${DIRECTIVE_CLASS_DECORATOR} ${metadataProperty('selector')} ${LITERAL_OR_TEMPLATE_ELEMENT}`;
export const COMPONENT_OR_DIRECTIVE_SELECTOR_LITERAL = `:matches(${COMPONENT_SELECTOR_LITERAL}, ${DIRECTIVE_SELECTOR_LITERAL})`;
export const INPUTS_METADATA_PROPERTY_LITERAL = `${COMPONENT_OR_DIRECTIVE_CLASS_DECORATOR} ${metadataProperty('inputs')} > ArrayExpression ${LITERAL_OR_TEMPLATE_ELEMENT}`;
export const INPUT_ALIAS = [
  `:matches(PropertyDefinition, MethodDefinition[kind='set']) ${INPUT_DECORATOR} > CallExpression > Literal`,
  `:matches(PropertyDefinition, MethodDefinition[kind='set']) ${INPUT_DECORATOR} > CallExpression > TemplateLiteral > TemplateElement`,
  `:matches(PropertyDefinition, MethodDefinition[kind='set']) ${INPUT_DECORATOR} > CallExpression > ${ALIAS_PROPERTY_VALUE}`,
  `PropertyDefinition > CallExpression[callee.name='input'] > ${ALIAS_PROPERTY_VALUE}`,
  `PropertyDefinition > CallExpression:has(MemberExpression[object.name='input'][property.name='required']) > ${ALIAS_PROPERTY_VALUE}`,
].join(',');
export const OUTPUTS_METADATA_PROPERTY_LITERAL = `${COMPONENT_OR_DIRECTIVE_CLASS_DECORATOR} ${metadataProperty('outputs')} > ArrayExpression ${LITERAL_OR_TEMPLATE_ELEMENT}`;
export const OUTPUT_ALIAS = [
  `:matches(PropertyDefinition, MethodDefinition[kind='get']) ${OUTPUT_DECORATOR} ${LITERAL_OR_TEMPLATE_ELEMENT}`,
  `PropertyDefinition > CallExpression[callee.name='output'] > ${ALIAS_PROPERTY_VALUE}`,
].join(',');
export const OUTPUT_PROPERTY_OR_GETTER = [
  `:matches(PropertyDefinition, MethodDefinition[kind='get'])[computed=false]:has(${OUTPUT_DECORATOR}) > :matches(Identifier, Literal)`,
  `PropertyDefinition[computed=false]:has(CallExpression[callee.name='output']) > :matches(Identifier, Literal)`,
].join(',');

// Angular metadata.
export const ANGULAR_CLASS_DECORATORS = new Set(['Component', 'Directive', 'Injectable', 'NgModule', 'Pipe']);
export const ANGULAR_LIFECYCLE_INTERFACES = new Set([
  'AfterContentChecked', 'AfterContentInit', 'AfterViewChecked', 'AfterViewInit', 'DoBootstrap', 'DoCheck', 'OnChanges', 'OnDestroy', 'OnInit',
]);
export const ANGULAR_LIFECYCLE_METHODS = new Set([...ANGULAR_LIFECYCLE_INTERFACES].map((name) => `ng${name}`));
const DIRECTIVE_LIFECYCLE_METHODS = new Set([
  'ngAfterContentChecked', 'ngAfterContentInit', 'ngAfterViewChecked', 'ngAfterViewInit', 'ngOnChanges', 'ngOnDestroy', 'ngOnInit', 'ngDoCheck',
]);
export const ANGULAR_CLASS_DECORATOR_LIFECYCLE_METHOD_MAPPER = new Map([
  ['Component', DIRECTIVE_LIFECYCLE_METHODS],
  ['Directive', DIRECTIVE_LIFECYCLE_METHODS],
  ['Injectable', new Set(['ngOnDestroy'])],
  ['NgModule', new Set(['ngDoBootstrap'])],
  ['Pipe', new Set(['ngOnDestroy'])],
]);

// AST helpers.
export const isIdentifier = (node) => node?.type === 'Identifier';
export const isLiteral = (node) => node.type === 'Literal';
const isStringLiteral = (node) => isLiteral(node) && typeof node.value === 'string';
export const isTemplateElement = (node) => node.type === 'TemplateElement';
export const isTemplateLiteral = (node) => node.type === 'TemplateLiteral';
export const isArrayExpression = (node) => node.type === 'ArrayExpression';
export const isObjectExpression = (node) => node.type === 'ObjectExpression';
export const isProperty = (node) => node.type === 'Property';
export const isMemberExpression = (node) => node.type === 'MemberExpression';
export const isClassDeclaration = (node) => node.type === 'ClassDeclaration';
export const isPropertyDefinition = (node) => node.type === 'PropertyDefinition';
const isMethodDefinition = (node) => node.type === 'MethodDefinition';
export const isPropertyOrMethodDefinition = (node) => isPropertyDefinition(node) || isMethodDefinition(node);
const isCallExpression = (node) => node.type === 'CallExpression';

export function getNearestNodeFrom({ parent }, predicate) {
  while (parent && parent.type !== 'Program') {
    if (predicate(parent)) return parent;
    parent = parent.parent;
  }
  return null;
}

export function getDecoratorName({ expression }) {
  if (isIdentifier(expression)) return expression.name;
  return isCallExpression(expression) && isIdentifier(expression.callee) ? expression.callee.name : undefined;
}

export const getAngularClassDecorator = ({ decorators }) =>
  decorators?.map(getDecoratorName).filter(isNotNullOrUndefined).find((name) => ANGULAR_CLASS_DECORATORS.has(name));

export function getDecoratorArgument({ expression }) {
  if (!isCallExpression(expression) || expression.arguments.length === 0) return undefined;
  const [arg] = expression.arguments;
  return isObjectExpression(arg) && arg.properties ? arg : undefined;
}

export function getDecoratorPropertyValue(decorator, name) {
  const properties = getDecoratorArgument(decorator)?.properties.filter(isProperty) ?? [];
  return properties.find(({ key }) => isIdentifier(key) && key.name === name)?.value;
}

export const getDeclaredMethods = ({ body: { body } }) => body.filter(isMethodDefinition);

export function getMethodName({ computed, key }) {
  if (isStringLiteral(key)) return key.value;
  return isIdentifier(key) && !computed ? key.name : undefined;
}

export function getDeclaredAngularLifecycleInterfaces(node) {
  return (node.implements ?? [])
    .map(({ expression }) => expression)
    .filter((expression) => isIdentifier(expression) || isMemberExpression(expression))
    .map((expression) => (isIdentifier(expression) ? expression.name : isIdentifier(expression.property) ? expression.property.name : undefined))
    .filter(isNotNullOrUndefined)
    .filter((name) => ANGULAR_LIFECYCLE_INTERFACES.has(name));
}

export function getRawText(node) {
  if (isIdentifier(node)) return node.name;
  if (isPropertyDefinition(node) || isMethodDefinition(node) || isProperty(node)) return getRawText(node.key);
  if (isLiteral(node)) return String(node.value);
  if (isTemplateElement(node)) return node.value.raw;
  if (isTemplateLiteral(node)) return node.quasis[0].value.raw;
  throw Error(`Unexpected \`node.type\` provided: ${node.type}`);
}

// Selector checks for component-selector and directive-selector.
const OPTION_TYPE_ATTRIBUTE = 'attribute';
const OPTION_TYPE_ELEMENT = 'element';
export const OPTION_STYLE_CAMEL_CASE = 'camelCase';
export const OPTION_STYLE_KEBAB_CASE = 'kebab-case';
const SELECTOR_TYPE_MAPPER = { [OPTION_TYPE_ATTRIBUTE]: 'attrs', [OPTION_TYPE_ELEMENT]: 'element' };

const SelectorValidator = {
  camelCase: (selector) => /^[a-zA-Z0-9[\]]+$/.test(selector),
  kebabCase: (selector) => /^[a-z0-9]+(-[a-z0-9]+)*$/.test(selector),
  prefixRegex: (prefix) => new RegExp(`^\\[?(${prefix})`),
  prefix(prefix, selectorStyle) {
    const regex = this.prefixRegex(prefix);
    return (selector) => {
      if (!prefix) return true;
      if (!regex.test(selector)) return false;
      const selectorAfterPrefix = selector.replace(regex, '');
      if (selectorStyle === OPTION_STYLE_CAMEL_CASE) {
        return !selectorAfterPrefix || selectorAfterPrefix[0] === selectorAfterPrefix[0].toUpperCase();
      } else if (selectorStyle === OPTION_STYLE_KEBAB_CASE) {
        return !selectorAfterPrefix || selectorAfterPrefix[0] === '-';
      }
      throw Error('Invalid selector style!');
    };
  },
  selectorAfterPrefix(prefix) {
    const regex = this.prefixRegex(prefix);
    return (selector) => Boolean(selector.replace(regex, ''));
  },
};

const getValidSelectors = (selectors, types) =>
  selectors.reduce((previous, current) => previous.concat(types.reduce((acc, type) => (current[type] ? acc.concat(current[type]) : acc), [])), []);

function reportWithPrefix(messageId) {
  return (node, prefix, context) => {
    context.report({ node, messageId, data: { prefix: toHumanReadableText(prefix ? arrayify(prefix) : []) } });
  };
}
export const reportPrefixError = reportWithPrefix('prefixFailure');
export const reportSelectorAfterPrefixError = reportWithPrefix('selectorAfterPrefixFailure');
export const reportStyleError = (node, style, context) => context.report({ node, messageId: 'styleFailure', data: { style } });
export const reportStyleAndPrefixError = (node, style, prefix, context) =>
  context.report({ node, messageId: 'styleAndPrefixFailure', data: { style, prefix: toHumanReadableText(prefix ? arrayify(prefix) : []) } });
export const reportTypeError = (node, type, context) => context.report({ node, messageId: 'typeFailure', data: { type } });

export function parseSelectorNode(node) {
  if (isLiteral(node)) return CssSelector.parse(node.raw);
  if (isTemplateLiteral(node) && node.quasis[0]) return CssSelector.parse(node.quasis[0].value.raw);
  return null;
}

function getActualSelectorType(node) {
  const listSelectors = parseSelectorNode(node);
  if (!listSelectors || listSelectors.length === 0) return null;
  const [firstSelector] = listSelectors;
  if (Array.isArray(firstSelector.attrs) && firstSelector.attrs.length > 0) return OPTION_TYPE_ATTRIBUTE;
  if (firstSelector.element != null && firstSelector.element !== '' && firstSelector.element !== '*') return OPTION_TYPE_ELEMENT;
  return null;
}

export function checkValidOptions(type, prefix, style) {
  const typeOption = arrayify(type);
  const isTypeOptionValid = typeOption.length > 0 && typeOption.every((argument) => [OPTION_TYPE_ELEMENT, OPTION_TYPE_ATTRIBUTE].includes(argument));
  const isPrefixOptionValid = prefix === undefined || prefix === '' || (Array.isArray(prefix) && prefix.length === 0) || prefix.length > 0;
  const isStyleOptionValid = [OPTION_STYLE_CAMEL_CASE, OPTION_STYLE_KEBAB_CASE].includes(style);
  return isTypeOptionValid && isPrefixOptionValid && isStyleOptionValid;
}

export function checkSelector(node, typeOption, prefixOption, styleOption, parsedSelectors) {
  const types = arrayify(typeOption || ['attrs', OPTION_TYPE_ELEMENT]).reduce((previous, current) => previous.concat(SELECTOR_TYPE_MAPPER[current]), []);
  const styleValidator = styleOption === OPTION_STYLE_KEBAB_CASE ? SelectorValidator.kebabCase : SelectorValidator.camelCase;
  const listSelectors = parsedSelectors ?? parseSelectorNode(node);
  if (!listSelectors) return null;
  const validSelectors = getValidSelectors(listSelectors, types);
  const prefixArray = prefixOption ? arrayify(prefixOption) : [];
  const noPrefix = !prefixOption || prefixArray.length === 0;
  return {
    hasExpectedPrefix: noPrefix || validSelectors.some((selector) => prefixArray.some((prefix) => SelectorValidator.prefix(prefix, styleOption)(selector))),
    hasExpectedType: validSelectors.length > 0,
    hasExpectedStyle: validSelectors.some((selector) => styleValidator(selector)),
    hasSelectorAfterPrefix: noPrefix || validSelectors.some((selector) => prefixArray.some((prefix) => SelectorValidator.selectorAfterPrefix(prefix)(selector))),
  };
}

function isMultipleConfigOption(option) {
  return Array.isArray(option) && option.length >= 1 && option.length <= 2 && option.every((config) => typeof config.type === 'string');
}

export function normalizeOptionsToConfigs(option) {
  const configByType = new Map();
  if (isMultipleConfigOption(option)) {
    const types = option.map((config) => config.type);
    if (new Set(types).size !== types.length) {
      throw new Error('Invalid rule config: Each config object in the options array must have a unique "type" property (either "element" or "attribute")');
    }
    for (const config of option) configByType.set(config.type, config);
  } else {
    for (const type of arrayify(option.type)) configByType.set(type, { type, prefix: option.prefix, style: option.style });
  }
  return configByType;
}

export function getApplicableConfig(rawSelectors, configByType) {
  if (configByType.size > 1) {
    const actualType = getActualSelectorType(rawSelectors);
    return (actualType && configByType.get(actualType)) || null;
  }
  const firstEntry = configByType.entries().next();
  return firstEntry.done ? null : firstEntry.value[1];
}
