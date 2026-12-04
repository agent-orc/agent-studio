import { Directive, ElementRef, afterRenderEffect, inject, input } from '@angular/core';

@Directive({ selector: '[appEvidenceTarget]', standalone: true })
export class EvidenceTargetDirective {
  readonly appEvidenceTarget = input.required<boolean>();
  private readonly host = inject(ElementRef<HTMLElement>).nativeElement;

  constructor() {
    afterRenderEffect(() => {
      if (!this.appEvidenceTarget()) return;
      this.host.focus({ preventScroll: true });
      this.host.scrollIntoView({ block: 'center' });
    });
  }
}
