// Ported from angular-eslint 21.3.1 (@angular-eslint/eslint-plugin-template, MIT License).
// Detection logic and messages are kept identical; autofixes and suggestions are not ported.
import {
  ASTWithSource,
  LiteralArray,
  LiteralMap,
  LiteralPrimitive,
  TmplAstBoundAttribute,
  TmplAstTextAttribute,
} from '@angular/compiler';
import ariaQuery from 'aria-query';

import { createRule, getDomElements, getTemplateParserServices, toPattern } from '../rule-utils.mjs';

export default createRule({
  meta: {
    type: 'suggestion',
    schema: [],
    messages: {
      validAria: 'The `{{attribute}}` is an invalid ARIA attribute',
      validAriaValue:
        'The `{{attribute}}` has an invalid value. Check the valid values at https://raw.githack.com/w3c/aria/stable/#roles',
    },
  },
  create(context) {
    const parserServices = getTemplateParserServices(context);
    const domElements = [...getDomElements()];
    const elementNamePattern = toPattern([...domElements, ...domElements.map((element) => element.toUpperCase())]);
    return {
      [`Element[name=${elementNamePattern}] > :matches(BoundAttribute, TextAttribute)[name=/^aria-.+/]`](node) {
        const { name: attribute, sourceSpan } = node;
        const ariaPropertyDefinition = ariaQuery.aria.get(attribute);
        const loc = parserServices.convertNodeSourceSpanToLoc(sourceSpan);
        if (!ariaPropertyDefinition) {
          context.report({ loc, messageId: 'validAria', data: { attribute } });
          return;
        }
        const ast = extractASTFrom(node);
        if (canIgnoreNode(ast) || isValidAriaPropertyValue(ariaPropertyDefinition, ast.value)) return;
        context.report({ loc, messageId: 'validAriaValue', data: { attribute } });
      },
    };
  },
});

function canIgnoreNode(ast) {
  const isLiteralCollection = ast instanceof LiteralArray || ast instanceof LiteralMap;
  const isPrimitive = ast instanceof LiteralPrimitive || ast instanceof TmplAstTextAttribute;
  return !isLiteralCollection && !isPrimitive;
}

function extractASTFrom(attribute) {
  return attribute instanceof TmplAstBoundAttribute && attribute.value instanceof ASTWithSource ? attribute.value.ast : attribute;
}

function isBooleanLike(value) {
  return typeof value === 'boolean' || value === 'false' || value === 'true';
}

function isInteger(value) {
  // Loose equality on purpose, as in angular-eslint.
  return !Number.isNaN(value) && parseInt(Number(value)) == value && !Number.isNaN(parseInt(value, 10));
}

function isNumeric(value) {
  return !Number.isNaN(Number.parseFloat(value)) && Number.isFinite(Number(value));
}

function isNil(value) {
  return value == null;
}

function isString(value) {
  return typeof value == 'string';
}

function isTristate(value) {
  return (isString(value) && value === 'mixed') || isBooleanLike(value) || isNil(value);
}

function isValidAriaPropertyValue({ allowundefined, type, values }, attributeValue) {
  if (allowundefined && isNil(attributeValue)) return true;
  switch (type) {
    case 'boolean':
      return isBooleanLike(attributeValue);
    case 'tristate':
      return isTristate(attributeValue);
    case 'id':
    case 'idlist':
      return true;
    case 'integer':
      return isInteger(attributeValue);
    case 'number':
      return isNumeric(attributeValue);
    case 'string':
      return isString(attributeValue);
    case 'token':
    case 'tokenlist': {
      const parsedValue = isBooleanLike(attributeValue) ? JSON.parse(attributeValue) : attributeValue;
      return Boolean(values?.includes(parsedValue));
    }
  }
}
