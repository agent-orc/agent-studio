export function positionReferencePopover(panel: HTMLElement, anchor: HTMLElement): void {
  const view = anchor.ownerDocument.defaultView;
  if (!view) return;
  const bounds = anchor.getBoundingClientRect();
  const inset = 8;
  const width = panel.offsetWidth;
  const height = panel.offsetHeight;
  const below = view.innerHeight - bounds.bottom;
  const above = bounds.top;
  const alignBelow = below >= height || below >= above;
  panel.style.left = `${Math.max(inset, Math.min(bounds.left, view.innerWidth - width - inset))}px`;
  panel.style.top = `${Math.max(inset, Math.min(
    alignBelow ? bounds.bottom : bounds.top - height,
    view.innerHeight - height - inset,
  ))}px`;
}
