// Lifecycle rules ported from angular-eslint 21.3.1 (MIT License). Rule logic
// and messages are unchanged; fixes and suggestions are not ported.
import {
  ANGULAR_CLASS_DECORATOR_LIFECYCLE_METHOD_MAPPER,
  ANGULAR_LIFECYCLE_INTERFACES,
  ANGULAR_LIFECYCLE_METHODS,
  COMPONENT_CLASS_DECORATOR,
  DIRECTIVE_CLASS_DECORATOR,
  INJECTABLE_CLASS_DECORATOR,
  MODULE_CLASS_DECORATOR,
  PIPE_CLASS_DECORATOR,
  createRule,
  decoratorDefinition,
  getAngularClassDecorator,
  getDeclaredAngularLifecycleInterfaces,
  getDeclaredMethods,
  getMethodName,
  methodDefinition,
  toPattern,
} from './utils.mjs';

const STYLE_GUIDE_LINK = 'https://angular.dev/style-guide#use-lifecycle-hook-interfaces';
const angularDecoratorsPattern = toPattern(['Component', 'Directive', 'Injectable', 'NgModule', 'Pipe']);
const angularLifecycleMethodsPattern = toPattern([...ANGULAR_LIFECYCLE_METHODS]);

export const contextualLifecycle = createRule({
  messages: {
    contextualLifecycle: `Angular will not invoke the \`{{methodName}}\` lifecycle method within \`@{{classDecoratorName}}()\` classes`,
  },
  create(context) {
    function checkContext({ parent: classDeclaration }, decorator) {
      const allowedMethods = ANGULAR_CLASS_DECORATOR_LIFECYCLE_METHOD_MAPPER.get(decorator);
      for (const method of getDeclaredMethods(classDeclaration)) {
        const methodName = getMethodName(method);
        if (!methodName || !ANGULAR_LIFECYCLE_METHODS.has(methodName) || allowedMethods?.has(methodName)) continue;
        context.report({ node: method.key, messageId: 'contextualLifecycle', data: { classDecoratorName: decorator, methodName } });
      }
    }
    return {
      [COMPONENT_CLASS_DECORATOR]: (node) => checkContext(node, 'Component'),
      [DIRECTIVE_CLASS_DECORATOR]: (node) => checkContext(node, 'Directive'),
      [INJECTABLE_CLASS_DECORATOR]: (node) => checkContext(node, 'Injectable'),
      [MODULE_CLASS_DECORATOR]: (node) => checkContext(node, 'NgModule'),
      [PIPE_CLASS_DECORATOR]: (node) => checkContext(node, 'Pipe'),
    };
  },
});

export const noAsyncLifecycleMethod = createRule({
  messages: { noAsyncLifecycleMethod: 'Angular Lifecycle method should not be async' },
  create(context) {
    return {
      [`${decoratorDefinition(angularDecoratorsPattern)} > ClassBody > MethodDefinition[key.name=${angularLifecycleMethodsPattern}]`](node) {
        if (node.value.async === true) context.report({ node: node.key, messageId: 'noAsyncLifecycleMethod' });
      },
    };
  },
});

export const noEmptyLifecycleMethod = createRule({
  messages: { noEmptyLifecycleMethod: 'Lifecycle methods should not be empty' },
  create(context) {
    return {
      [`${decoratorDefinition(angularDecoratorsPattern)} > ClassBody > ${methodDefinition(angularLifecycleMethodsPattern)}[value.body.body.length=0]`](node) {
        context.report({ node, messageId: 'noEmptyLifecycleMethod' });
      },
    };
  },
});

export const useLifecycleInterface = createRule({
  messages: {
    useLifecycleInterface: `Lifecycle interface '{{interfaceName}}' should be implemented for method '{{methodName}}'. (${STYLE_GUIDE_LINK})`,
  },
  create(context) {
    return {
      [`MethodDefinition[key.name=${angularLifecycleMethodsPattern}]`](node) {
        const {
          key,
          parent: { parent },
        } = node;
        if (!getAngularClassDecorator(parent)) return;
        // An `override` method leaves the implementation to the base class.
        if (node.override) return;
        const methodName = key.name;
        const interfaceName = methodName.slice(2);
        const implemented = getDeclaredAngularLifecycleInterfaces(parent).includes(
          ANGULAR_LIFECYCLE_INTERFACES.has(interfaceName) ? interfaceName : undefined,
        );
        if (implemented) return;
        context.report({ node: key, messageId: 'useLifecycleInterface', data: { interfaceName, methodName } });
      },
    };
  },
});
