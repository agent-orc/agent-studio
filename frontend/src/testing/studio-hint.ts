import { DebugElement, getDebugNode } from '@angular/core';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';

/** Read the bound hint, including values Angular never reflects into the DOM. */
export function studioHint(element: Element | null | undefined): string | null {
  if (!element) return null;
  const host = getDebugNode(element) as DebugElement;
  return host.injector.get(AppTooltipDirective, null, { self: true })?.appTooltip() ?? null;
}
