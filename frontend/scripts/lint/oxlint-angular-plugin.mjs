// Oxlint JS plugin with the angular-eslint TypeScript rules the frontend uses.
// Ported from angular-eslint 21.3.1 (MIT License, Copyright (c) 2020 James
// Henry) with the rule logic and messages kept identical, so rule names,
// findings and existing `eslint-disable` comments stay valid. The upstream
// package is not loaded directly because it requires ESLint as a peer
// dependency. The parity test in scripts/lint/parity/ guards the behaviour.
import {
  componentMaxInlineDeclarations,
  computedMustReturn,
  noImplicitTakeUntilDestroyed,
  preferInject,
  preferOnPushComponentChangeDetection,
  preferStandalone,
  usePipeTransformInterface,
} from './oxlint-angular/class-rules.mjs';
import {
  noInputRename,
  noInputsMetadataProperty,
  noOutputNative,
  noOutputOnPrefix,
  noOutputRename,
  noOutputsMetadataProperty,
  noQueriesMetadataProperty,
  preferOutputEmitterRef,
  preferOutputReadonly,
} from './oxlint-angular/input-output-rules.mjs';
import { contextualLifecycle, noAsyncLifecycleMethod, noEmptyLifecycleMethod, useLifecycleInterface } from './oxlint-angular/lifecycle-rules.mjs';
import { componentSelector, directiveSelector } from './oxlint-angular/selector-rules.mjs';

export default {
  meta: { name: '@angular-eslint' },
  rules: {
    'component-max-inline-declarations': componentMaxInlineDeclarations,
    'component-selector': componentSelector,
    'computed-must-return': computedMustReturn,
    'contextual-lifecycle': contextualLifecycle,
    'directive-selector': directiveSelector,
    'no-async-lifecycle-method': noAsyncLifecycleMethod,
    'no-empty-lifecycle-method': noEmptyLifecycleMethod,
    'no-implicit-take-until-destroyed': noImplicitTakeUntilDestroyed,
    'no-input-rename': noInputRename,
    'no-inputs-metadata-property': noInputsMetadataProperty,
    'no-output-native': noOutputNative,
    'no-output-on-prefix': noOutputOnPrefix,
    'no-output-rename': noOutputRename,
    'no-outputs-metadata-property': noOutputsMetadataProperty,
    'no-queries-metadata-property': noQueriesMetadataProperty,
    'prefer-inject': preferInject,
    'prefer-on-push-component-change-detection': preferOnPushComponentChangeDetection,
    'prefer-output-emitter-ref': preferOutputEmitterRef,
    'prefer-output-readonly': preferOutputReadonly,
    'prefer-standalone': preferStandalone,
    'use-lifecycle-interface': useLifecycleInterface,
    'use-pipe-transform-interface': usePipeTransformInterface,
  },
};
