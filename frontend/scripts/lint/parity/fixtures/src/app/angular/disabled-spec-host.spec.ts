/* eslint-disable @angular-eslint/prefer-on-push-component-change-detection, @angular-eslint/component-max-inline-declarations -- spec hosts */
import { Component } from '@angular/core';

@Component({ selector: 'app-spec-host', template: '<p>Spec host</p>' })
export class SpecHostComponent {}

@Component({ selector: 'spec-host-wrong', template: '<p>Wrong prefix</p>' })
export class WrongPrefixHostComponent {}
