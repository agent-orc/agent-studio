import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { ProjectPhoneNavComponent } from './project-phone-nav.component';
import { PROJECT_RAIL_ITEMS, type ProjectRailGroupView, type ProjectRailKey } from '../project-shell/project-shell.config';

const item = (key: ProjectRailKey) => PROJECT_RAIL_ITEMS.find(entry => entry.key === key)!;

const GROUPS: readonly ProjectRailGroupView[] = [
  { id: item('overview').group, label: 'Insight', nodes: [{ item: item('overview'), children: [item('security')] }] },
  { id: item('settings').group, label: 'Config', nodes: [{ item: item('settings'), children: [] }] },
];

describe('ProjectPhoneNavComponent', () => {
  let fixture: ComponentFixture<ProjectPhoneNavComponent>;
  let root: HTMLElement;
  const get = (id: string) => root.querySelector<HTMLElement>(`[data-testid="project-phone-nav-${id}"]`);

  beforeEach(async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    fixture = TestBed.createComponent(ProjectPhoneNavComponent);
    fixture.componentRef.setInput('projectName', 'Alpha');
    fixture.componentRef.setInput('groups', GROUPS);
    fixture.componentRef.setInput('current', item('overview'));
    root = fixture.nativeElement as HTMLElement;
    document.body.appendChild(root);
    await fixture.whenStable();
  });

  afterEach(() => {
    root.remove();
    TestBed.resetTestingModule();
  });

  async function openSheet(): Promise<void> {
    get('button')!.click();
    await vi.waitFor(async () => {
      await fixture.whenStable();
      expect(document.activeElement).toBe(get('close'));
    });
  }

  it('names the current page on the button and follows a change', async () => {
    expect(get('button')!.textContent).toContain(item('overview').label);
    expect(get('button')!.getAttribute('aria-expanded')).toBe('false');
    expect(get('sheet')).toBeNull();
    fixture.componentRef.setInput('current', item('settings'));
    await fixture.whenStable();
    expect(get('button')!.textContent).toContain(item('settings').label);
  });

  it('lists every group and page, sub-pages after their parent, and marks the current one', async () => {
    await openSheet();
    expect(get('button')!.getAttribute('aria-expanded')).toBe('true');
    expect([...root.querySelectorAll('[data-testid="project-phone-nav-group"]')].map(row => row.textContent!.trim())).toEqual(['Insight', 'Config']);
    const rows = [...root.querySelectorAll('[data-testid^="project-phone-nav-page-"]')];
    expect(rows.map(row => row.textContent!.trim())).toEqual(['overview', 'security', 'settings'].map(key => item(key as ProjectRailKey).label));
    expect(rows.every(row => row.querySelector('app-studio-icon'))).toBe(true);
    expect(rows.map(row => row.getAttribute('aria-current'))).toEqual(['page', null, null]);
  });

  it('closes the sheet, returns the focus and then opens the chosen page or the feed', async () => {
    const chosen: string[] = [];
    fixture.componentInstance.pageSelect.subscribe(page => chosen.push(page.key));
    fixture.componentInstance.openFeed.subscribe(() => chosen.push('feed'));
    for (const [control, result] of [['page-security', 'security'], ['feed', 'feed']]) {
      await openSheet();
      get(control)!.click();
      await vi.waitFor(() => expect(chosen.at(-1)).toBe(result));
      await fixture.whenStable();
      expect(get('sheet')).toBeNull();
      expect(document.activeElement).toBe(get('button'));
    }
    expect(chosen).toEqual(['security', 'feed']);
  });
});
