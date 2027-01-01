import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { IconComponent } from './icon.component';
import type { IconName } from '../../models/icon-name';
import { ICON_NAMES } from './icon-paths';

function render(name: IconName, label?: string): HTMLElement {
  const fixture = TestBed.createComponent(IconComponent);
  fixture.componentRef.setInput('name', name);
  if (label !== undefined) fixture.componentRef.setInput('label', label);
  fixture.detectChanges();
  return fixture.nativeElement as HTMLElement;
}

describe('IconComponent', () => {
  it.each(ICON_NAMES)('draws %s with at least one path', (name) => {
    const paths = [...render(name).querySelectorAll('svg path')];
    expect(paths.length).toBeGreaterThan(0);
    for (const path of paths) expect(path.getAttribute('d')).toMatch(/^m/i);
  });

  it('draws strokes in the text colour on a 24 x 24 grid', () => {
    const svg = render('box').querySelector('svg')!;
    expect(svg.getAttribute('viewBox')).toBe('0 0 24 24');
    expect(svg.getAttribute('fill')).toBe('none');
    expect(svg.getAttribute('stroke')).toBe('currentColor');
    expect(svg.getAttribute('stroke-width')).toBe('1.8');
  });

  it('is hidden from assistive technology without a label', () => {
    const icon = render('search');
    expect(icon.getAttribute('aria-hidden')).toBe('true');
    expect(icon.hasAttribute('role')).toBe(false);
    expect(icon.hasAttribute('aria-label')).toBe(false);
  });

  it('is an image with the given name when it has a label', () => {
    const icon = render('alert-triangle', 'Concern');
    expect(icon.getAttribute('role')).toBe('img');
    expect(icon.getAttribute('aria-label')).toBe('Concern');
    expect(icon.hasAttribute('aria-hidden')).toBe(false);
  });
});
