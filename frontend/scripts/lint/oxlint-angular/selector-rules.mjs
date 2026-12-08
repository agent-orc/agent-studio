// component-selector and directive-selector, ported from angular-eslint 21.3.1
// (MIT License). Rule logic and messages are unchanged; fixes are not ported.
import {
  COMPONENT_CLASS_DECORATOR,
  DIRECTIVE_CLASS_DECORATOR,
  OPTION_STYLE_KEBAB_CASE,
  arrayify,
  checkSelector,
  checkValidOptions,
  createRule,
  getApplicableConfig,
  getDecoratorPropertyValue,
  isIdentifier,
  isMemberExpression,
  normalizeOptionsToConfigs,
  parseSelectorNode,
  reportPrefixError,
  reportSelectorAfterPrefixError,
  reportStyleAndPrefixError,
  reportStyleError,
  reportTypeError,
} from './utils.mjs';

const STYLE_GUIDE_LINK = 'https://angular.dev/style-guide#choosing-component-selectors';
const SHADOW_DOM_ENCAPSULATED_STYLE_LINK = 'https://github.com/angular-eslint/angular-eslint/issues/534';
const DEFAULT_OPTIONS = [{ type: undefined, prefix: 'app', style: undefined }];

// Shared start of both rules: the selector node, its parsed form and the config that applies to it.
function resolveSelector(node, configByType) {
  const rawSelectors = getDecoratorPropertyValue(node, 'selector');
  if (!rawSelectors) return null;
  const parsedSelectors = parseSelectorNode(rawSelectors);
  if (!parsedSelectors || parsedSelectors.length === 0) return null;
  const applicableConfig = getApplicableConfig(rawSelectors, configByType);
  if (!applicableConfig) return null;
  const { type, prefix, style } = applicableConfig;
  if (!checkValidOptions(type, prefix, style)) return null;
  return { rawSelectors, parsedSelectors, type, prefix, style };
}

function hasEncapsulationShadowDomProperty(node) {
  const value = getDecoratorPropertyValue(node, 'encapsulation');
  return (
    value &&
    isMemberExpression(value) &&
    isIdentifier(value.object) &&
    value.object.name === 'ViewEncapsulation' &&
    isIdentifier(value.property) &&
    value.property.name === 'ShadowDom'
  );
}

export const componentSelector = createRule({
  messages: {
    prefixFailure: `The selector should start with one of these prefixes: {{prefix}} (${STYLE_GUIDE_LINK})`,
    styleFailure: `The selector should be {{style}} (${STYLE_GUIDE_LINK})`,
    styleAndPrefixFailure: `The selector should be {{style}} and start with one of these prefixes: {{prefix}} (${STYLE_GUIDE_LINK} and ${STYLE_GUIDE_LINK})`,
    typeFailure: `The selector should be used as an {{type}} (${STYLE_GUIDE_LINK})`,
    shadowDomEncapsulatedStyleFailure: `The selector of a ShadowDom-encapsulated component should be \`${OPTION_STYLE_KEBAB_CASE}\` (${SHADOW_DOM_ENCAPSULATED_STYLE_LINK})`,
    selectorAfterPrefixFailure: `There should be a selector after the {{prefix}} prefix`,
  },
  defaultOptions: DEFAULT_OPTIONS,
  create(context, [options]) {
    if (!options) return {};
    const configByType = normalizeOptionsToConfigs(options);
    return {
      [COMPONENT_CLASS_DECORATOR](node) {
        const resolved = resolveSelector(node, configByType);
        if (!resolved) return;
        const { rawSelectors, parsedSelectors, type, prefix, style } = resolved;
        // ShadowDom-encapsulated components must use kebab-case (angular-eslint issue 534).
        const overrideStyle = style !== OPTION_STYLE_KEBAB_CASE && hasEncapsulationShadowDomProperty(node) ? OPTION_STYLE_KEBAB_CASE : style;
        const hasExpectedSelector = checkSelector(rawSelectors, type, prefix, overrideStyle, parsedSelectors);
        if (hasExpectedSelector === null) return;
        const isShadowDom = style !== overrideStyle;
        if (isShadowDom && !parsedSelectors.some((selector) => selector.element && selector.element.includes('-'))) {
          context.report({ node: rawSelectors, messageId: 'shadowDomEncapsulatedStyleFailure' });
          return;
        }
        if (!hasExpectedSelector.hasExpectedType) {
          reportTypeError(rawSelectors, type, context);
        } else if (!hasExpectedSelector.hasSelectorAfterPrefix) {
          if (prefix !== undefined && arrayify(prefix).length > 0) reportSelectorAfterPrefixError(rawSelectors, prefix, context);
        } else if (!hasExpectedSelector.hasExpectedStyle) {
          if (style !== overrideStyle) {
            context.report({ node: rawSelectors, messageId: 'shadowDomEncapsulatedStyleFailure' });
          } else if (!hasExpectedSelector.hasExpectedPrefix && prefix !== undefined) {
            reportStyleAndPrefixError(rawSelectors, style, prefix, context);
          } else {
            reportStyleError(rawSelectors, style, context);
          }
        } else if (!hasExpectedSelector.hasExpectedPrefix) {
          if (prefix !== undefined && arrayify(prefix).length > 0) reportPrefixError(rawSelectors, prefix, context);
        }
      },
    };
  },
});

export const directiveSelector = createRule({
  messages: {
    prefixFailure: 'The selector should start with one of these prefixes: {{prefix}}',
    styleFailure: 'The selector should be {{style}}',
    typeFailure: 'The selector should be used as an {{type}}',
    selectorAfterPrefixFailure: `There should be a selector after the {{prefix}} prefix`,
  },
  defaultOptions: DEFAULT_OPTIONS,
  create(context, [options]) {
    if (!options) return {};
    const configByType = normalizeOptionsToConfigs(options);
    return {
      [DIRECTIVE_CLASS_DECORATOR](node) {
        const resolved = resolveSelector(node, configByType);
        if (!resolved) return;
        const { rawSelectors, parsedSelectors, type, prefix, style } = resolved;
        const hasExpectedSelector = checkSelector(rawSelectors, type, prefix, style, parsedSelectors);
        if (hasExpectedSelector === null) return;
        if (!hasExpectedSelector.hasExpectedType) {
          reportTypeError(rawSelectors, type, context);
        } else if (!hasExpectedSelector.hasSelectorAfterPrefix) {
          if (prefix !== undefined) reportSelectorAfterPrefixError(rawSelectors, prefix, context);
        } else if (!hasExpectedSelector.hasExpectedStyle) {
          reportStyleError(rawSelectors, style, context);
        } else if (!hasExpectedSelector.hasExpectedPrefix) {
          if (prefix !== undefined && arrayify(prefix).length > 0) reportPrefixError(rawSelectors, prefix, context);
        }
      },
    };
  },
});
