import { TestBed } from '@angular/core/testing';
import fixture from '../../../../../../../../testdata/code-quality.json';
import { ensureBrowserStorage, withStorageValues } from '../../../../../../testing/browser-storage';
import { address } from '../quality-data';
import { RulesComponent } from './rules';

describe('Rules', () => {
  const key = 'studio.code-quality.minutes';
  beforeEach(() => ensureBrowserStorage());
  afterEach(() => TestBed.resetTestingModule());

  function render() {
    const component = TestBed.createComponent(RulesComponent);
    component.componentRef.setInput('data', fixture.latest);
    component.componentRef.setInput('graph', fixture.dependencies);
    component.componentRef.setInput('items', fixture.findings.items);
    component.componentRef.setInput('route', address());
    component.detectChanges();
    return component;
  }

  it('explains a failed save and clears the alert after a successful retry', async () => {
    await withStorageValues(localStorage, { [key]: null }, async () => {
      const component = render();
      const host: HTMLElement = component.nativeElement;
      const field = host.querySelector('input')!;
      field.value = '120';
      const write = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
        throw new Error('Storage disabled');
      });
      try {
        field.dispatchEvent(new Event('change'));
        component.detectChanges();
        expect(host.querySelector('[role="alert"]')?.textContent).toContain('could not save');
        expect(localStorage.getItem(key)).toBeNull();
      } finally {
        write.mockRestore();
      }
      field.dispatchEvent(new Event('change'));
      component.detectChanges();
      expect(host.querySelector('[role="alert"]')).toBeNull();
      expect(localStorage.getItem(key)).toBe('[120,90,30]');
    });
  });
  it('recovers invalid stored minutes, rejects fractions and saves valid changes for the next visit', async () => {
    await withStorageValues(localStorage, { [key]: '[1,-1,3]' }, async () => {
      const component = render();
      const host: HTMLElement = component.nativeElement;
      const field = host.querySelectorAll('input')[1];
      const change = (value: string) => {
        field.value = value;
        field.dispatchEvent(new Event('change'));
        component.detectChanges();
      };
      change('1.5');
      expect(field.value).toBe('90');
      change('240');
      expect(component.componentInstance.effort()).toEqual({ total: 0.5, added: 0.5 });
      expect(TestBed.createComponent(RulesComponent).componentInstance.minutes()).toEqual([
        60, 240, 30,
      ]);
    });
  });
});
