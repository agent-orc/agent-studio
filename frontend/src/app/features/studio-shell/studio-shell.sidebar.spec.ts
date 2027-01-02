import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { StudioShellComponent } from './studio-shell.component';
import { StudioTabStateService } from '../../core/navigation/studio-tab-state.service';
import { UiPreferencesService } from '../../core/workspace/ui-preferences.service';
import { WorkspaceOverlaysService } from '../../core/workspace/workspace-overlays.service';
import { WORKSPACE_DIRECTORY_PROVIDER } from '../../services/workspace-directory.provider';

const TABS_KEY = 'atp.studio.tabs.v1';
const SIDEBAR_KEY = 'atp.studio.sidebarCollapsed.v1';

async function mount() {
  await TestBed.configureTestingModule({
    imports: [StudioShellComponent],
    providers: [WORKSPACE_DIRECTORY_PROVIDER, provideZonelessChangeDetection(), provideHttpClient(),
      provideHttpClientTesting(), provideRouter([])],
  }).compileComponents();
  const fixture = TestBed.createComponent(StudioShellComponent);
  fixture.componentRef.setInput('knownProjectNames', ['Alpha', 'Beta']);
  fixture.detectChanges();
  const root = fixture.nativeElement as HTMLElement;
  return { fixture, root, component: fixture.componentInstance, tabs: TestBed.inject(StudioTabStateService) };
}

function click(root: HTMLElement, testid: string): void {
  root.querySelector<HTMLElement>(`[data-testid="${testid}"]`)!.click();
}

describe('StudioShellComponent Increment 3 sidebar (AGT-5019)', () => {
  beforeEach(() => {
    localStorage.removeItem(TABS_KEY);
    localStorage.removeItem(SIDEBAR_KEY);
    history.replaceState(null, '', window.location.pathname);
  });

  afterEach(() => {
    localStorage.removeItem(TABS_KEY);
    localStorage.removeItem(SIDEBAR_KEY);
  });

  it('renders the four groups and their items in prototype order', async () => {
    const { root } = await mount();
    const groups = Array.from(root.querySelectorAll<HTMLElement>('[data-testid^="studio-nav-group-"]'));
    const layout = groups.map(group => ({
      label: group.querySelector('.studio-nav__group-label')!.textContent!.trim(),
      items: Array.from(group.querySelectorAll('.studio-nav__label')).map(label => label.textContent!.trim()),
    }));

    expect(layout).toEqual([
      { label: 'Work', items: ['Overview', 'Journal', 'Taskboard', 'Projects', 'Goals', 'Decisions', 'Progress & Story', 'Benchmark', 'Chat'] },
      { label: 'Context', items: ['Documents', 'Wiki', 'Team', 'Instructions'] },
      { label: 'Run', items: ['Development', 'Delivery', 'Builds & tests', 'Code quality', 'Operations', 'Insights'] },
      { label: 'Administration', items: ['Users', 'Installation', 'Workspace settings', 'Style system'] },
    ]);
  });

  it('has no activity bar, editor tab strip or header More menu', async () => {
    const { root } = await mount();
    expect(root.querySelector('[data-testid="studio-activity-bar"]')).toBeNull();
    expect(root.querySelector('[data-testid="studio-tabbar"]')).toBeNull();
    expect(root.querySelector('[data-testid="studio-tablist"]')).toBeNull();
    expect(root.querySelector('[data-testid="studio-nav-more"]')).toBeNull();
    expect(root.querySelector('app-studio-navigation-header')).toBeNull();
    expect(root.querySelector('[data-testid="studio-statusbar"]')).not.toBeNull();
  });

  it('marks the item that owns the open view as the current page', async () => {
    const { fixture, root, tabs } = await mount();
    const current = () => Array.from(root.querySelectorAll('[aria-current="page"]'))
      .map(item => item.getAttribute('data-nav-item'));

    tabs.open({ kind: 'board', projectName: '__all__' });
    fixture.detectChanges();
    expect(current()).toEqual(['taskboard']);

    tabs.open({ kind: 'hub', projectName: 'Alpha', section: 'wiki' });
    fixture.detectChanges();
    expect(current()).toEqual(['wiki']);

    TestBed.inject(WorkspaceOverlaysService).open('access');
    tabs.open({ kind: 'workspace-settings' });
    fixture.detectChanges();
    expect(current()).toEqual(['users']);
  });

  it('opens the mapped view for each item through the existing views', async () => {
    const { fixture, root, tabs, component } = await mount();
    let chatToggles = 0;
    component.chatToggle.subscribe(() => chatToggles++);

    click(root, 'studio-nav-taskboard');
    expect(tabs.activeTab()).toEqual({ kind: 'board', projectName: '__all__' });

    click(root, 'studio-nav-decisions');
    expect(tabs.activeTab()).toEqual({ kind: 'decision-desk', view: 'needs' });

    // AGT-5022: Documents navigates to the board route; the app's route sync opens the view.
    click(root, 'studio-nav-documents');
    expect(window.location.hash).toBe('#/workbenches?board=1');

    // AGT-5116: with All projects the Wiki of the workspace opens, not the first project's.
    click(root, 'studio-nav-wiki');
    expect(tabs.activeTab()).toEqual({ kind: 'welcome', page: 'wiki' });

    click(root, 'studio-nav-delivery');
    expect(tabs.activeTab()).toEqual({ kind: 'welcome', page: 'delivery', view: 'environments' });

    click(root, 'studio-nav-instructions');
    expect(tabs.activeTab()).toEqual({ kind: 'workspace-settings' });
    expect(TestBed.inject(WorkspaceOverlaysService).section()).toBe('prompts');
    expect(window.location.hash).toBe('#/instructions');

    click(root, 'studio-nav-projects');
    expect(tabs.activeTab()).toEqual({ kind: 'welcome', page: 'projects' });
    fixture.detectChanges();
    // AGT-5388: the Projects page shows only the portfolio table; the
    // workspace tree ("Workspaces and destinations") was removed.
    expect(root.querySelector('[data-testid="studio-projects"]')).toBeNull();
    expect(root.textContent).not.toContain('Workspaces and destinations');

    click(root, 'studio-nav-chat');
    expect(chatToggles).toBe(0);
    expect(tabs.activeTab()).toEqual({ kind: 'welcome', page: 'chat' });
  });

  // AGT-5388: the project page replaced the tree's per-project Documents row.
  it('opens the Documents board of the open project, and of all projects otherwise', async () => {
    const { root, tabs } = await mount();
    tabs.open({ kind: 'hub', projectName: 'Alpha', section: 'overview' });
    click(root, 'studio-nav-documents');
    expect(window.location.hash).toBe('#/projects/alpha/workbenches?board=1');

    tabs.open({ kind: 'board', projectName: '__all__' });
    window.location.hash = '';
    click(root, 'studio-nav-documents');
    expect(window.location.hash).toBe('#/workbenches?board=1');
  });

  it('opens Style system in the same shell and links to the Handbook from the footer', async () => {
    const { root, tabs } = await mount();
    click(root, 'studio-nav-style-system');
    expect(tabs.activeTab()).toEqual({ kind: 'welcome', page: 'style-system' });
    const handbook = root.querySelector<HTMLAnchorElement>('.studio-nav__footer a')!;
    expect(handbook.textContent).toContain('Handbook');
    expect(handbook.href).toContain('/docs/start/README.md');
  });

  it('lets the header project picker choose the project of the Instructions page (AGT-5022)', async () => {
    const { fixture, root, component, tabs } = await mount();
    const overlays = TestBed.inject(WorkspaceOverlaysService);
    click(root, 'studio-nav-instructions');
    fixture.detectChanges();
    expect(component.activeProjectName()).toBeNull();

    component.pickProject('Beta');
    fixture.detectChanges();
    expect(tabs.activeTab()).toEqual({ kind: 'workspace-settings' });
    expect(overlays.instructionsProject()).toBe('beta');
    expect(window.location.hash).toBe('#/instructions?project=beta');
    expect(component.activeProjectName()).toBe('Beta');
    expect(root.querySelector('[data-testid="studio-nav-instructions"]')!.getAttribute('aria-current')).toBe('page');

    component.pickProject(null);
    expect(window.location.hash).toBe('#/instructions');
    expect(component.activeProjectName()).toBeNull();
    // Away from Instructions the picker keeps its former behaviour.
    click(root, 'studio-nav-delivery');
    component.pickProject('Alpha');
    expect(tabs.activeTab()).toEqual({ kind: 'board', projectName: 'Alpha' });
  });

  it('opens Goals, Insights, Wiki and Progress workspace-wide with All projects and per project otherwise (AGT-5116)', async () => {
    const { component, tabs } = await mount();
    tabs.open({ kind: 'board', projectName: '__all__' });
    component.onNavItem('goals');
    expect(tabs.activeTab()).toEqual({ kind: 'team', teamMemberId: 'goals' });
    component.onNavItem('insights');
    expect(tabs.activeTab()).toEqual({ kind: 'welcome', page: 'insights' });
    component.onNavItem('wiki');
    expect(tabs.activeTab()).toEqual({ kind: 'welcome', page: 'wiki' });
    component.onNavItem('progress');
    expect(tabs.activeTab()).toEqual({ kind: 'welcome', page: 'progress' });

    // The header picker keeps the view and switches it to one project and back.
    component.pickProject('Beta');
    expect(tabs.activeTab()).toEqual({ kind: 'welcome', page: 'progress', projectName: 'Beta' });
    component.onNavItem('wiki');
    expect(tabs.activeTab()).toMatchObject({ kind: 'hub', projectName: 'Beta', section: 'wiki' });
    component.onNavItem('insights');
    expect(tabs.activeTab()).toMatchObject({ kind: 'hub', projectName: 'Beta', section: 'cycle-time' });
    component.pickProject(null);
    expect(tabs.activeTab()).toEqual({ kind: 'welcome', page: 'insights' });
    component.onNavItem('goals');
    component.pickProject('Alpha');
    expect(tabs.activeTab()).toMatchObject({ kind: 'team', teamMemberId: expect.stringMatching(/^goals:/) });
    component.pickProject(null);
    expect(tabs.activeTab()).toEqual({ kind: 'team', teamMemberId: 'goals' });

    // AGT-5288: a goal page belongs to Goals, so the picker opens the Goals of the picked project.
    tabs.open({ kind: 'goal', projectName: 'PROJ-1', goalKey: 'AGT-G1' });
    component.pickProject('Alpha');
    expect(tabs.activeTab()).toMatchObject({ kind: 'team', teamMemberId: expect.stringMatching(/^goals:/) });
  });

  it('switches between the views of an area from the view bar', async () => {
    const { fixture, root, tabs } = await mount();
    click(root, 'studio-nav-operations');
    fixture.detectChanges();
    expect(tabs.activeTab()).toEqual({ kind: 'welcome', page: 'operations', view: 'overview' });
    expect(root.querySelector('[data-testid="studio-view-tab-overview"]')?.getAttribute('aria-selected')).toBe('true');

    // AGT-5023: Topology is the Structure view; its own route stays.
    click(root, 'studio-view-tab-structure');
    fixture.detectChanges();
    expect(tabs.activeTab()).toEqual({ kind: 'structure' });
    expect(root.querySelector('[data-testid="studio-view-tab-structure"]')?.getAttribute('aria-selected')).toBe('true');

    click(root, 'studio-view-tab-hosts');
    fixture.detectChanges();
    expect(tabs.activeTab()).toEqual({ kind: 'workspace-settings' });
    expect(TestBed.inject(WorkspaceOverlaysService).section()).toBe('remote-hosts');
    expect(root.querySelector('[data-testid="studio-nav-operations"]')?.getAttribute('aria-current')).toBe('page');
  });

  it('collapses to the icon rail and keeps the choice as a UI preference', async () => {
    const { fixture, root } = await mount();
    click(root, 'studio-sidebar-collapse');
    fixture.detectChanges();

    expect(root.querySelector('[data-testid="studio-sidebar"]')?.classList).toContain('studio-nav--rail');
    expect(root.querySelector('[data-testid="app-root"]')?.classList).toContain('studio--rail');
    expect(localStorage.getItem(SIDEBAR_KEY)).toBe('1');
    expect(root.querySelector('[data-testid="studio-nav-wiki"]')?.getAttribute('aria-label')).toBe('Wiki');

    TestBed.inject(UiPreferencesService).setSidebarCollapsed(false);
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="studio-sidebar"]')?.classList).not.toContain('studio-nav--rail');
  });

  it('closes the phone drawer with Escape and returns focus to the menu button', async () => {
    const { fixture, root, component } = await mount();
    click(root, 'studio-nav-menu');
    fixture.detectChanges();
    expect(component.panelState.mobileNavOpen()).toBe(true);
    expect(root.querySelector('[data-testid="studio-nav-backdrop"]')).not.toBeNull();

    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    fixture.detectChanges();
    expect(component.panelState.mobileNavOpen()).toBe(false);
    expect(document.activeElement).toBe(root.querySelector('[data-testid="studio-nav-menu"]'));
  });
});
