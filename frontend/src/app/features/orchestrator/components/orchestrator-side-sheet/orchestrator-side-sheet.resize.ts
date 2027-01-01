/**
 * Drag the left-edge splitter to resize the panel. The orchestrator
 * sits on the right of the viewport (flex-direction: row-reverse on
 * .app-shell), so dragging the handle LEFT widens the panel: dx =
 * startX - clientX, newWidth = startW + dx. `setWidth` persists and clamps.
 */
export function dragPanelWidth(event: MouseEvent, startW: number, setWidth: (width: number) => void): void {
  event.preventDefault();
  const startX = event.clientX;
  const onMove = (e: MouseEvent) => setWidth(startW + (startX - e.clientX));
  const onUp = () => {
    window.removeEventListener('mousemove', onMove);
    window.removeEventListener('mouseup', onUp);
    document.body.style.cursor = '';
    document.body.style.userSelect = '';
  };
  document.body.style.cursor = 'ew-resize';
  document.body.style.userSelect = 'none';
  window.addEventListener('mousemove', onMove);
  window.addEventListener('mouseup', onUp);
}
