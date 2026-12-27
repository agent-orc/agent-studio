/* eslint-disable @angular-eslint/prefer-on-push-component-change-detection, @angular-eslint/component-max-inline-declarations */
import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { Component, provideZonelessChangeDetection } from '@angular/core';
import { SettingRowComponent } from './setting-row.component';

@Component({
  standalone: true,
  imports: [SettingRowComponent],
  template: `
    <sui-setting-row label="Branch" hint="Work starts here." controlId="branch" source="Workspace default">
      <input id="branch" />
    </sui-setting-row>
    <sui-setting-row label="Colour" [block]="true"><p settingHint role="status">Saved</p><button type="button">Pick</button></sui-setting-row>
  `,
})
class HostComponent {}

describe('SettingRowComponent', () => {
  async function mount(): Promise<HTMLElement[]> {
    await TestBed.configureTestingModule({
      imports: [HostComponent],
      providers: [provideZonelessChangeDetection()],
    }).compileComponents();
    const fixture = TestBed.createComponent(HostComponent);
    fixture.detectChanges();
    return Array.from((fixture.nativeElement as HTMLElement).querySelectorAll<HTMLElement>('sui-setting-row'));
  }

  it('labels the projected control and shows hint and source', async () => {
    const [row] = await mount();
    expect(row.querySelector('label')?.getAttribute('for')).toBe('branch');
    expect(row.querySelector('.setting-row__hint')?.textContent).toBe('Work starts here.');
    const control = row.querySelector('.setting-row__control')!;
    expect(control.querySelector('input')).not.toBeNull();
    expect(control.querySelector('.setting-row__source')?.textContent).toBe('Workspace default');
  });

  it('renders plain text for a label without a control id', async () => {
    const [, row] = await mount();
    expect(row.querySelector('label')).toBeNull();
    expect(row.querySelector('span.setting-row__label')?.textContent).toBe('Colour');
    expect(row.querySelector('.setting-row__source')).toBeNull();
  });

  it('keeps marked hints beside the label and marks a block row', async () => {
    const [plain, row] = await mount();
    expect(row.querySelector('.setting-row__text [role="status"]')?.textContent).toBe('Saved');
    expect(row.querySelector('.setting-row__control button')).not.toBeNull();
    expect(row.classList.contains('setting-row--block')).toBe(true);
    expect(plain.classList.contains('setting-row--block')).toBe(false);
  });
});
