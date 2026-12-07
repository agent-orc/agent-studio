// Component, pipe, injection and signal rules ported from angular-eslint
// 21.3.1 (MIT License). Rule logic and messages are unchanged; fixes and
// suggestions are not ported.
import {
  COMPONENT_CLASS_DECORATOR,
  DIRECTIVE_CLASS_DECORATOR,
  PIPE_CLASS_DECORATOR,
  createRule,
  decoratorDefinition,
  getAngularClassDecorator,
  getDecoratorArgument,
  getDecoratorName,
  getDecoratorPropertyValue,
  getNearestNodeFrom,
  isArrayExpression,
  isClassDeclaration,
  isLiteral,
  isMemberExpression,
  isProperty,
  isPropertyDefinition,
  isTemplateLiteral,
  metadataProperty,
  toPattern,
} from './utils.mjs';

const NEW_LINE_REGEXP = /\r\n|\r|\n/;

function getLinesCount(node) {
  if (isTemplateLiteral(node)) return node.quasis[0].value.raw.trim().split(NEW_LINE_REGEXP).length;
  if (isLiteral(node)) return node.raw.trim().split(NEW_LINE_REGEXP).length;
  return 0;
}

export const componentMaxInlineDeclarations = createRule({
  messages: {
    componentMaxInlineDeclarations: '`{{propertyType}}` has too many lines ({{lineCount}}). Maximum allowed is {{max}}',
  },
  defaultOptions: [{ template: 3, styles: 3, animations: 15 }],
  create(context, [{ template = 3, styles = 3, animations = 15 }]) {
    const report = (node, lineCount, max, propertyType) =>
      context.report({ node, messageId: 'componentMaxInlineDeclarations', data: { lineCount, max, propertyType } });
    return {
      [`${COMPONENT_CLASS_DECORATOR} Property[key.name='template']`]({ value }) {
        const lineCount = getLinesCount(value);
        if (lineCount > template) report(value, lineCount, template, 'template');
      },
      [`${COMPONENT_CLASS_DECORATOR} Property[key.name='styles']`]({ value }) {
        const lineCount = isArrayExpression(value)
          ? value.elements.reduce((lines, element) => lines + (element ? getLinesCount(element) : 0), 0)
          : getLinesCount(value);
        if (lineCount > styles) report(value, lineCount, styles, 'styles');
      },
      [`${COMPONENT_CLASS_DECORATOR} Property[key.name='animations']`]({ value }) {
        if (!isArrayExpression(value) || value.elements.length === 0) return;
        const animationsBracketsSize = 2;
        const lineCount = Math.max(value.loc.end.line - value.loc.start.line - animationsBracketsSize, 1);
        if (lineCount > animations) report(value, lineCount, animations, 'animations');
      },
    };
  },
});

export const preferOnPushComponentChangeDetection = createRule({
  messages: {
    preferOnPushComponentChangeDetection: "The component's `changeDetection` value should be set to `ChangeDetectionStrategy.OnPush`",
  },
  create(context) {
    const changeDetectionMetadataProperty = metadataProperty('changeDetection');
    const withoutChangeDetectionDecorator = `${COMPONENT_CLASS_DECORATOR}:matches([expression.arguments.length=0], [expression.arguments.0.type='ObjectExpression']:not(:has(${changeDetectionMetadataProperty})))`;
    const nonChangeDetectionOnPushProperty = `${COMPONENT_CLASS_DECORATOR} > CallExpression > ObjectExpression > ${changeDetectionMetadataProperty}:matches([value.type='Identifier'][value.name='undefined'], [value.object.name='ChangeDetectionStrategy'][value.property.name!='OnPush'])`;
    return {
      [[withoutChangeDetectionDecorator, nonChangeDetectionOnPushProperty].join(',')](node) {
        context.report({ node: nodeToReport(node), messageId: 'preferOnPushComponentChangeDetection' });
      },
    };
  },
});

function nodeToReport(node) {
  if (!isProperty(node)) return node;
  return isMemberExpression(node.value) ? node.value.property : node.value;
}

const STANDALONE_GUIDE_URL = 'https://angular.dev/reference/migrations/standalone';

export const preferStandalone = createRule({
  messages: {
    preferStandalone: `Components, Directives and Pipes should not opt out of standalone. Following this guide is highly recommended: ${STANDALONE_GUIDE_URL}`,
  },
  create(context) {
    const check = (node) => {
      const standalone = getDecoratorPropertyValue(node, 'standalone');
      // Leave the standalone property alone if it was set to true or not present.
      if (!standalone || (isLiteral(standalone) && standalone.value === true)) return;
      if (!getDecoratorArgument(node)) return;
      context.report({ node: standalone.parent, messageId: 'preferStandalone' });
    };
    return {
      [COMPONENT_CLASS_DECORATOR]: check,
      [DIRECTIVE_CLASS_DECORATOR]: check,
      [PIPE_CLASS_DECORATOR]: check,
    };
  },
});

const PRIMITIVE_TYPE_ANNOTATIONS = new Set([
  'TSStringKeyword', 'TSNumberKeyword', 'TSBooleanKeyword', 'TSBigIntKeyword', 'TSSymbolKeyword', 'TSAnyKeyword', 'TSUnknownKeyword',
]);
const INJECTION_DECORATORS = new Set(['Inject', 'Optional', 'Self', 'SkipSelf', 'Host']);

export const preferInject = createRule({
  messages: {
    preferInject:
      "Prefer using the inject() function over constructor parameter injection. Use Angular's migration schematic to automatically refactor: ng generate @angular/core:inject",
  },
  create(context) {
    function shouldReportParameter(param) {
      const isParameterProperty = param.type === 'TSParameterProperty';
      const actualParam = isParameterProperty ? param.parameter : param;
      if (actualParam.decorators?.some((decorator) => INJECTION_DECORATORS.has(getDecoratorName(decorator)))) return true;
      if (isParameterProperty) return true;
      const { typeAnnotation } = actualParam;
      return typeAnnotation ? !PRIMITIVE_TYPE_ANNOTATIONS.has(typeAnnotation.typeAnnotation.type) : false;
    }
    return {
      [`${decoratorDefinition(toPattern(['Component', 'Directive', 'Injectable', 'Pipe']))} > ClassBody > MethodDefinition[kind="constructor"]`](node) {
        for (const param of node.value.params ?? []) {
          if (shouldReportParameter(param)) context.report({ node: param, messageId: 'preferInject' });
        }
      },
    };
  },
});

export const usePipeTransformInterface = createRule({
  messages: { usePipeTransformInterface: 'Pipes should implement `PipeTransform` interface' },
  create(context) {
    return {
      "ClassDeclaration:not(:has(TSClassImplements:matches([expression.name='PipeTransform'], [expression.property.name='PipeTransform']))) > Decorator[expression.callee.name='Pipe']"({
        parent: classDeclaration,
      }) {
        context.report({ node: classDeclaration.id ?? classDeclaration, messageId: 'usePipeTransformInterface' });
      },
    };
  },
});

export const computedMustReturn = createRule({
  messages: { computedMissingReturn: 'computed() is missing a return value' },
  create(context) {
    const functionStack = [];
    const enterFunction = (node) => functionStack.push({ node, hasReturn: false });
    function exitFunction(node) {
      const funcInfo = functionStack.pop();
      const { parent } = node;
      if (parent?.type !== 'CallExpression' || parent.callee.type !== 'Identifier' || parent.callee.name !== 'computed' || parent.arguments[0] !== node) {
        return;
      }
      // Arrow function without a body.
      if (node.type === 'ArrowFunctionExpression' && node.expression) return;
      if (!funcInfo?.hasReturn) context.report({ node: parent, messageId: 'computedMissingReturn' });
    }
    return {
      ArrowFunctionExpression: enterFunction,
      'ArrowFunctionExpression:exit': exitFunction,
      FunctionExpression: enterFunction,
      'FunctionExpression:exit': exitFunction,
      ReturnStatement(node) {
        if (node.argument && functionStack.length > 0) functionStack[functionStack.length - 1].hasReturn = true;
      },
    };
  },
});

const RXJS_INTEROP_LINK = 'https://angular.dev/ecosystem/rxjs-interop/take-until-destroyed';
const DEPENDENCY_INJECTION_CONTEXT = 'https://angular.dev/guide/di/dependency-injection-context';

export const noImplicitTakeUntilDestroyed = createRule({
  messages: {
    noImplicitTakeUntilDestroyed: `\`takeUntilDestroyed()\` must be called with an explicit \`DestroyRef\` parameter when used outside of an injection context. See more at ${DEPENDENCY_INJECTION_CONTEXT} and ${RXJS_INTEROP_LINK}`,
  },
  create(context) {
    return {
      CallExpression(node) {
        if (node.callee.type !== 'Identifier' || node.callee.name !== 'takeUntilDestroyed' || node.arguments.length > 0 || isInInjectionContext(node)) {
          return;
        }
        context.report({ node, messageId: 'noImplicitTakeUntilDestroyed' });
      },
    };
  },
});

function isInInjectionContext(node) {
  for (let current = node; current; current = current.parent) {
    if (isInFactoryFunction(current)) return true;
    if (isPropertyDefinition(current) || (current.type === 'MethodDefinition' && current.kind === 'constructor')) {
      const classDeclaration = getNearestNodeFrom(current, isClassDeclaration);
      if (!classDeclaration) continue;
      const decorator = getAngularClassDecorator(classDeclaration);
      if (decorator && decorator !== 'NgModule') return true;
    }
  }
  return false;
}

function isInFactoryFunction(node) {
  if (node.type !== 'ArrowFunctionExpression' && node.type !== 'FunctionExpression') return false;
  const { parent } = node;
  if (!isProperty(parent)) return false;
  return parent.key.type === 'Identifier' && ['factory', 'useFactory'].includes(parent.key.name);
}
