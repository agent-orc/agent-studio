// Ported from angular-eslint 21.3.1 (@angular-eslint/eslint-plugin-template, MIT License).
// Detection logic and messages are kept identical; autofixes and suggestions are not ported.
import { createRule, getAttributeValue, getTemplateParserServices } from '../rule-utils.mjs';

export default createRule({
  meta: {
    type: 'suggestion',
    schema: [],
    messages: { altText: '<{{element}}/> element must have a text alternative.' },
  },
  create(context) {
    const parserServices = getTemplateParserServices(context);
    return {
      'Element[name=/^(img|area|object|input)$/i]'(node) {
        if (isValidNode(node)) return;
        context.report({
          loc: parserServices.convertElementSourceSpanToLoc(context, node),
          messageId: 'altText',
          data: { element: node.name },
        });
      },
    };
  },
});

function isValidNode(node) {
  const tagName = node.name.toLowerCase();
  if (tagName === 'img') return isValidImgNode(node);
  if (tagName === 'object') return isValidObjectNode(node);
  if (tagName === 'area') return isValidAreaNode(node);
  return isValidInputNode(node);
}

/** `<img>` needs an `alt` attribute or `attr.alt` binding. */
function isValidImgNode(node) {
  return node.attributes.some(({ name }) => isAlt(name)) || node.inputs.some(({ name }) => isAlt(name));
}

/** `<object>` needs a `title` or `aria-label` attribute or binding, or text content. */
function isValidObjectNode(node) {
  let hasTitleAttribute = false;
  let hasAriaLabelAttribute = false;
  for (const attribute of node.attributes) {
    hasTitleAttribute = hasTitleAttribute || attribute.name === 'title';
    hasAriaLabelAttribute = hasAriaLabelAttribute || isAriaLabel(attribute.name);
  }
  if (hasTitleAttribute || hasAriaLabelAttribute) return true;
  let hasTitleBinding = false;
  let hasAriaLabelBinding = false;
  for (const input of node.inputs) {
    hasTitleBinding = hasTitleBinding || input.name === 'title';
    hasAriaLabelBinding = hasAriaLabelBinding || isAriaLabel(input.name);
  }
  if (hasTitleBinding || hasAriaLabelBinding) return true;
  return node.children.length > 0 && !!node.children[0].value;
}

/** `<area>` needs an `alt` or `aria-label` attribute or binding. */
function isValidAreaNode(node) {
  let hasAltAttribute = false;
  let hasAriaLabelAttribute = false;
  for (const attribute of node.attributes) {
    hasAltAttribute = hasAltAttribute || isAlt(attribute.name);
    hasAriaLabelAttribute = hasAriaLabelAttribute || isAriaLabel(attribute.name);
  }
  if (hasAltAttribute || hasAriaLabelAttribute) return true;
  let hasAltBinding = false;
  let hasAriaLabelBinding = false;
  for (const input of node.inputs) {
    hasAltBinding = hasAltBinding || isAlt(input.name);
    hasAriaLabelBinding = hasAriaLabelBinding || isAriaLabel(input.name);
  }
  return hasAltBinding || hasAriaLabelBinding;
}

/** Only `<input type="image">` needs a text alternative, checked like `<area>`. */
function isValidInputNode(node) {
  return getAttributeValue(node, 'type') !== 'image' || isValidAreaNode(node);
}

function isAriaLabel(name) {
  return name === 'aria-label' || name === 'aria-labelledby';
}

function isAlt(name) {
  return name === 'alt';
}
