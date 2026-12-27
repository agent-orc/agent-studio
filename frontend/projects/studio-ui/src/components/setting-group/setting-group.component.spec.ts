/* eslint-disable @angular-eslint/prefer-on-push-component-change-detection, @angular-eslint/component-max-inline-declarations */
import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { Component, provideZonelessChangeDetection } from '@angular/core';
import { SettingGroupComponent } from './setting-group.component';

@Component({
  standalone: true,
  imports: [SettingGroupComponent],
  template: `
    <sui-setting-group heading="Identity"><span settingGroupAside>PROJ-1</span><p>Row</p></sui-setting-group>
    <sui-setting-group heading="Quota" description="Limits per week." />
  `,
})
class HostComponent {}

describe('SettingGroupComponent', () => {
  async function mount(): Promise<HTMLElement[]> {
    await TestBed.configureTestingModule({
      imports: [HostComponent],
      providers: [provideZonelessChangeDetection()],
    }).compileComponents();
    const fixture = TestBed.createComponent(HostComponent);
    fixture.detectChanges();
    return Array.from((fixture.nativeElement as HTMLElement).querySelectorAll<HTMLElement>('sui-setting-group'));
  }

  it('names each region by its own heading', async () => {
    const groups = await mount();
    const names = groups.map(group => {
      const id = group.querySelector('section')!.getAttribute('aria-labelledby')!;
      return document.getElementById(id)?.textContent ?? group.querySelector(`[id="${id}"]`)?.textContent;
    });
    expect(names).toEqual(['Identity', 'Quota']);
  });

  it('puts the aside in the heading line and the rows in the card', async () => {
    const [group] = await mount();
    expect(group.querySelector('.setting-group__head')?.textContent).toContain('PROJ-1');
    expect(group.querySelector('.setting-group__card')?.textContent?.trim()).toBe('Row');
  });

  it('shows a description only when there is one', async () => {
    const [plain, described] = await mount();
    expect(plain.querySelector('.setting-group__description')).toBeNull();
    expect(described.querySelector('.setting-group__description')?.textContent).toBe('Limits per week.');
  });
});
