import { TestBed } from '@angular/core/testing';
import { StageComponent } from './stage';

describe('City stage', () => {
  it('keeps WebGL optional when the browser lacks a context', () => {
    const get = vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue(null);
    try {
      const component = TestBed.createComponent(StageComponent);
      component.componentRef.setInput('picture', {
        buildings: [],
        tags: [],
        arcs: [],
        selected: null,
        flat: false,
      });
      component.detectChanges();
      TestBed.tick();
      component.detectChanges();
      expect(component.nativeElement.querySelector('[role="status"]')?.textContent).toContain(
        'WebGL',
      );
    } finally {
      get.mockRestore();
    }
  });
});
