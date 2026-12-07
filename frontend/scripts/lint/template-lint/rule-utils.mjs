// Helpers for the template rules, ported from angular-eslint 21.3.1
// (@angular-eslint/eslint-plugin-template/dist/utils and @angular-eslint/utils,
// MIT License). Logic is kept identical so the rules report what they did
// under ESLint.
import {
  ASTWithSource,
  LiteralArray,
  LiteralMap,
  LiteralPrimitive,
  ParenthesizedExpression,
  TmplAstBoundEvent,
  TmplAstElement,
} from '@angular/compiler';
import ariaQuery from 'aria-query';
import axobjectQuery from 'axobject-query';

const { dom, elementRoles, roles } = ariaQuery;

/** ESLint rule shape with angular-eslint's `defaultOptions` merge (typescript-eslint `applyDefault`). */
export function createRule({ meta, defaultOptions = [], create }) {
  return {
    meta,
    defaultOptions,
    create(context) {
      return create(context, applyDefault(defaultOptions, context.options));
    },
  };
}

function isObjectNotArray(value) {
  return typeof value === 'object' && value != null && !Array.isArray(value);
}

function deepMerge(first = {}, second = {}) {
  const keys = new Set([...Object.keys(first), ...Object.keys(second)]);
  return Object.fromEntries(
    [...keys].map((key) => {
      const firstHasKey = key in first;
      const secondHasKey = key in second;
      let value;
      if (firstHasKey && secondHasKey) {
        value = isObjectNotArray(first[key]) && isObjectNotArray(second[key]) ? deepMerge(first[key], second[key]) : second[key];
      } else {
        value = firstHasKey ? first[key] : second[key];
      }
      return [key, value];
    }),
  );
}

function applyDefault(defaultOptions, userOptions) {
  const options = structuredClone(defaultOptions);
  if (userOptions == null) return options;
  options.forEach((option, index) => {
    if (userOptions[index] !== undefined) {
      const userOption = userOptions[index];
      options[index] = isObjectNotArray(userOption) && isObjectNotArray(option) ? deepMerge(option, userOption) : userOption;
    }
  });
  return options;
}

export function getTemplateParserServices(context) {
  ensureTemplateParser(context);
  return context.sourceCode.parserServices;
}

export function ensureTemplateParser(context) {
  const services = context.sourceCode.parserServices;
  if (!services?.convertNodeSourceSpanToLoc || !services?.convertElementSourceSpanToLoc) {
    throw new Error("You have used a rule which requires '@angular-eslint/template-parser' to be used as the 'parser' in your ESLint config.");
  }
}

export function toPattern(value) {
  return RegExp(`^(${value.join('|')})$`);
}

let domElements = null;

export function getDomElements() {
  // The Angular compiler names svg and math roots with their namespace.
  return (domElements ??= new Set([...dom.keys(), 'slot', 'rb', 'template', 'selectedcontent', ':svg:svg', ':math:math']));
}

/** A representation of a property read, e.g. `<input [disabled]="disabled">`. */
export const PROPERTY_READ = Symbol('PROPERTY_READ');

export function getOriginalAttributeName(attribute) {
  const { details } = attribute.keySpan ?? {};
  if (!details) return attribute.name;
  if (attribute instanceof TmplAstBoundEvent) {
    return attribute.name === `${details}Change` ? attribute.name : details;
  }
  return details.replace('attr.', '');
}

export function getAttributeValue({ attributes, inputs }, attributeName) {
  const attributeOrInput = [...attributes, ...inputs].find(
    (attrOrInput) => getOriginalAttributeName(attrOrInput) === attributeName,
  );
  if (typeof attributeOrInput?.value === 'string') return attributeOrInput.value;
  if (!(attributeOrInput?.value instanceof ASTWithSource)) return null;
  const { ast } = attributeOrInput.value;
  if (ast instanceof LiteralArray) return ast.expressions;
  if (ast instanceof LiteralMap) {
    // Spread keys have no key property.
    return ast.keys.reduce((map, next, index) => (next.kind === 'spread' ? map : map.set(next.key, ast.values[index])), new Map());
  }
  if (ast instanceof LiteralPrimitive) return ast.value;
  return PROPERTY_READ;
}

export function getNearestNodeFrom({ parent }, predicate) {
  while (parent && parent.type !== 'Program') {
    if (predicate(parent)) return parent;
    parent = parent.parent;
  }
  return null;
}

export function isChildNodeOf(ast, childNodeName) {
  const traverseChildNodes = ({ children }) =>
    children.some((child) => child instanceof TmplAstElement && (child.name === childNodeName || traverseChildNodes(child)));
  return traverseChildNodes(ast);
}

export function isContentEditable(node) {
  const attribute = [...node.attributes, ...node.inputs].find((attr) => getOriginalAttributeName(attr) === 'contenteditable');
  const value = getAttributeValue(node, 'contenteditable');
  return !!attribute && (value === '' || String(value).toLowerCase() === 'true');
}

export function isDisabledElement(node) {
  const disabledAttr = [...node.attributes, ...node.inputs].find((attr) => getOriginalAttributeName(attr) === 'disabled');
  const disabledValue = getAttributeValue(node, 'disabled');
  if (disabledAttr && disabledValue !== undefined) return true;
  return String(getAttributeValue(node, 'aria-disabled')).toLowerCase() === 'true';
}

/**
 * Whether an element cannot be read by a screen reader: hidden by static or
 * literal styles, `aria-hidden`/`hidden`, `<input type="hidden">`, or a
 * hidden ancestor.
 */
export function isHiddenFromScreenReader(node) {
  if (
    getNearestNodeFrom(node, isElementHiddenFromScreenReader) ||
    hasHiddenStaticStyles(node) ||
    hasHiddenStaticNgStyles(node) ||
    hasHiddenDynamicStylesWithLiteralValues(node) ||
    isHtmlTruthy(node, 'aria-hidden') ||
    isHtmlTruthy(node, 'hidden')
  ) {
    return true;
  }
  if (node.name.toUpperCase() !== 'INPUT') return false;
  const type = getAttributeValue(node, 'type');
  return typeof type === 'string' && type.toUpperCase() === 'HIDDEN';
}

function hasHiddenStaticStyles(node) {
  const style = getAttributeValue(node, 'style');
  if (typeof style !== 'string') return false;
  const raw = style.replace(/[\s'"]/g, '');
  return raw.includes('display:none') || raw.includes('visibility:hidden');
}

function hasHiddenDynamicStylesWithLiteralValues(node) {
  return (
    getAttributeValue(node, 'style.display') === 'none' ||
    String(getAttributeValue(node, 'style.display.none')) === 'true' ||
    getAttributeValue(node, 'style.visibility') === 'hidden' ||
    String(getAttributeValue(node, 'style.visibility.hidden')) === 'true'
  );
}

function hasHiddenStaticNgStyles(node) {
  const ngStyle = getAttributeValue(node, 'ngStyle');
  return ngStyle instanceof Map && (ngStyle.get('display') === 'none' || ngStyle.get('visibility') === 'hidden');
}

function isHtmlTruthy(node, attributeName) {
  const value = getAttributeValue(node, attributeName);
  return value === '' || String(value) === 'true';
}

function isElementHiddenFromScreenReader(node) {
  return node instanceof TmplAstElement && isHiddenFromScreenReader(node);
}

const presentationRoles = new Set(['none', 'presentation']);

export function isPresentationRole(node) {
  const role = getAttributeValue(node, 'role');
  return typeof role === 'string' && presentationRoles.has(role);
}

export function isSemanticRoleElement(element, role, elementAttributes) {
  const { AXObjectRoles, elementAXObjects } = axobjectQuery;
  return Array.from(elementAXObjects.keys()).some(
    (htmlElement) =>
      htmlElement.name === element &&
      (htmlElement.attributes ?? []).every((htmlElemAttr) =>
        elementAttributes.find((elemAttr) => htmlElemAttr.name === elemAttr.name && htmlElemAttr.value === elemAttr.value),
      ) &&
      elementAXObjects.get(htmlElement)?.find((roleName) => AXObjectRoles.get(roleName)?.find((semanticRole) => semanticRole.name === role)),
  );
}

export function isLiteralPrimitive(node) {
  return node instanceof LiteralPrimitive;
}

export function isStringLiteralPrimitive(node) {
  return isLiteralPrimitive(node) && typeof node.value === 'string';
}

export function unwrapParenthesizedExpression(node) {
  return node instanceof ParenthesizedExpression ? node.expression : node;
}

function attributesComparator(conceptAttributes, node) {
  const attributesInputs = [...node.attributes, ...node.inputs];
  return conceptAttributes.every((conceptAttribute) =>
    attributesInputs.some(({ name }) => {
      if (node.name === 'a' && name === 'routerLink') return true;
      if (conceptAttribute.name !== name) return false;
      return !conceptAttribute.value || conceptAttribute.value === getAttributeValue(node, conceptAttribute.name);
    }),
  );
}

let interactiveElementRoleSchemas = null;
let nonInteractiveElementRoleSchemas = null;
let nonInteractiveRoles = null;
let interactiveElementAXObjectSchemas = null;

function getInteractiveElementRoleSchemas() {
  if (interactiveElementRoleSchemas === null) {
    // `progressbar` descends from `widget` but is read-only in practice;
    // `toolbar` does not, but supports aria-activedescendant.
    const interactiveRoles = new Set(
      [...roles.keys()]
        .filter((name) => {
          const role = roles.get(name);
          return role && !role.abstract && name !== 'progressbar' && role.superClass.some((classes) => classes.includes('widget'));
        })
        .concat('toolbar'),
    );
    interactiveElementRoleSchemas = [...elementRoles.entries()].reduce(
      (accumulator, [schema, roleSet]) => accumulator.concat([...roleSet].every((role) => interactiveRoles.has(role)) ? schema : []),
      [],
    );
  }
  return interactiveElementRoleSchemas;
}

function getNonInteractiveRoles() {
  if (nonInteractiveRoles === null) {
    nonInteractiveRoles = new Set(
      [...roles.keys()]
        .filter((name) => {
          const role = roles.get(name);
          return role && !role.abstract && name !== 'toolbar' && !role.superClass.some((classes) => classes.includes('widget'));
        })
        .concat('progressbar'),
    );
  }
  return nonInteractiveRoles;
}

function getNonInteractiveElementRoleSchemas() {
  if (nonInteractiveElementRoleSchemas === null) {
    nonInteractiveElementRoleSchemas = [...elementRoles.entries()].reduce(
      (accumulator, [schema, roleSet]) =>
        accumulator.concat([...roleSet].every((role) => getNonInteractiveRoles().has(role)) ? schema : []),
      [],
    );
  }
  return nonInteractiveElementRoleSchemas;
}

function getInteractiveElementAXObjectSchemas() {
  if (interactiveElementAXObjectSchemas === null) {
    const { AXObjects, elementAXObjects } = axobjectQuery;
    const interactiveAXObjects = new Set(Array.from(AXObjects.keys()).filter((name) => AXObjects.get(name).type === 'widget'));
    interactiveElementAXObjectSchemas = [...elementAXObjects.entries()].reduce(
      (accumulator, [schema, axObjectSet]) =>
        accumulator.concat(
          [...axObjectSet].every((role) => interactiveAXObjects.has(role))
            ? // The summary element should not have required attributes.
              schema.name === 'summary'
              ? { ...schema, attributes: [] }
              : schema
            : [],
        ),
      [],
    );
  }
  return interactiveElementAXObjectSchemas;
}

function checkIsInteractiveElement(node) {
  const matchesSchema = ({ attributes, name }) => node.name.toLowerCase() === name && attributesComparator(attributes ?? [], node);
  if (getInteractiveElementRoleSchemas().some(matchesSchema)) return true;
  if (getNonInteractiveElementRoleSchemas().some(matchesSchema)) return false;
  return getInteractiveElementAXObjectSchemas().some(matchesSchema);
}

export function isInherentlyInteractiveElement(node) {
  return getDomElements().has(node.name.toLowerCase()) && checkIsInteractiveElement(node);
}

export function isNonInteractiveRole(node) {
  return getNonInteractiveRoles().has(getAttributeValue(node, 'role'));
}
