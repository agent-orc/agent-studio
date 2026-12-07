// Template rules of the frontend lint chain: angular-eslint's
// `templateRecommended` and `templateAccessibility` sets plus the project
// rules that the former `eslint.config.js` added for `**/*.html` (AGT-4754 keeps names,
// severities and options unchanged).
import altText from './rules/alt-text.mjs';
import bananaInBox from './rules/banana-in-box.mjs';
import clickEventsHaveKeyEvents from './rules/click-events-have-key-events.mjs';
import conditionalComplexity from './rules/conditional-complexity.mjs';
import elementsContent from './rules/elements-content.mjs';
import eqeqeq from './rules/eqeqeq.mjs';
import interactiveSupportsFocus from './rules/interactive-supports-focus.mjs';
import labelHasAssociatedControl from './rules/label-has-associated-control.mjs';
import mouseEventsHaveKeyEvents from './rules/mouse-events-have-key-events.mjs';
import noAutofocus from './rules/no-autofocus.mjs';
import noDistractingElements from './rules/no-distracting-elements.mjs';
import noEmptyControlFlow from './rules/no-empty-control-flow.mjs';
import noInlineStyles from './rules/no-inline-styles.mjs';
import noNegatedAsync from './rules/no-negated-async.mjs';
import preferControlFlow from './rules/prefer-control-flow.mjs';
import roleHasRequiredAria from './rules/role-has-required-aria.mjs';
import tableScope from './rules/table-scope.mjs';
import validAria from './rules/valid-aria.mjs';

export const PLUGIN_PREFIX = '@angular-eslint/template/';

export const plugin = {
  'alt-text': altText,
  'banana-in-box': bananaInBox,
  'click-events-have-key-events': clickEventsHaveKeyEvents,
  'conditional-complexity': conditionalComplexity,
  'elements-content': elementsContent,
  eqeqeq,
  'interactive-supports-focus': interactiveSupportsFocus,
  'label-has-associated-control': labelHasAssociatedControl,
  'mouse-events-have-key-events': mouseEventsHaveKeyEvents,
  'no-autofocus': noAutofocus,
  'no-distracting-elements': noDistractingElements,
  'no-empty-control-flow': noEmptyControlFlow,
  'no-inline-styles': noInlineStyles,
  'no-negated-async': noNegatedAsync,
  'prefer-control-flow': preferControlFlow,
  'role-has-required-aria': roleHasRequiredAria,
  'table-scope': tableScope,
  'valid-aria': validAria,
};

export default {
  rules: {
    '@angular-eslint/template/alt-text': 'error',
    '@angular-eslint/template/banana-in-box': 'error',
    '@angular-eslint/template/click-events-have-key-events': 'error',
    '@angular-eslint/template/conditional-complexity': ['error', { maxComplexity: 5 }],
    '@angular-eslint/template/elements-content': 'error',
    '@angular-eslint/template/eqeqeq': 'error',
    '@angular-eslint/template/interactive-supports-focus': 'error',
    '@angular-eslint/template/label-has-associated-control': 'error',
    '@angular-eslint/template/mouse-events-have-key-events': 'error',
    '@angular-eslint/template/no-autofocus': 'error',
    '@angular-eslint/template/no-distracting-elements': 'error',
    '@angular-eslint/template/no-empty-control-flow': 'error',
    // Literal `style="..."` attributes bypass the design-system tokens.
    // Programmatic style bindings stay allowed for runtime geometry. Warning
    // while the codebase migrates (docs/quality/frontend/style-guide/migration-status.md).
    '@angular-eslint/template/no-inline-styles': ['warn', { allowNgStyle: true, allowBindToStyle: true }],
    '@angular-eslint/template/no-negated-async': 'error',
    '@angular-eslint/template/prefer-control-flow': 'error',
    '@angular-eslint/template/role-has-required-aria': 'error',
    '@angular-eslint/template/table-scope': 'error',
    '@angular-eslint/template/valid-aria': 'error',
  },
};
