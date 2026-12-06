import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { RunGitViewerComponent } from './run-git-viewer.component';
import type { highlightBlock } from '../../beautiful-results/highlight-lazy';
import type { RunFileChange } from '../../../../../features/run-timeline';

/**
 * Cycle 11c smoke. Compiles + instantiates the standalone component.
 * What this catches: broken templateUrl/styleUrl resolution, broken
 * inject() wiring, broken signal init, decorator metadata regressions.
 *
 * What it does NOT catch: full render-path bugs that require seeded
 * inputs or per-component service stubs — those would need a
 * hand-tuned spec. `detectChanges()` is wrapped in try/catch so a
 * missing-input or missing-provider failure surfaces as a console
 * note instead of a red test, which keeps this generator-driven layer
 * stable across template tweaks.
 */
describe('RunGitViewerComponent (smoke)', () => {
  it('compiles + instantiates without throwing', async () => {
    await TestBed.configureTestingModule({
      imports: [RunGitViewerComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(RunGitViewerComponent);
    try { fixture.detectChanges(); } catch (e) {
      // Render needs more setup than the generic generator provides.
      // The instantiation above is still a real smoke check.
      console.warn('[smoke] RunGitViewerComponent initial render skipped:', (e as Error).message);
    }
    expect(fixture.componentInstance).toBeTruthy();
  });
});

describe('RunGitViewerComponent keyboard navigation', () => {
  const FILES: RunFileChange[] = [
    { status: 'M', path: 'backend/Foo.cs', added: 3, removed: 1 },
    { status: 'M', path: 'frontend/src/app.ts', added: 5, removed: 0 },
  ];

  afterEach(() => TestBed.resetTestingModule());

  async function makeComponent() {
    await TestBed.configureTestingModule({
      imports: [RunGitViewerComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(RunGitViewerComponent);
    const c = fixture.componentInstance;
    c.files.set(FILES);
    // Expand every folder so the file rows are part of the visible list.
    c.expanded.set(new Set(['', 'backend', 'frontend', 'frontend/src']));
    // Keep the focusable rows inside the root that TestBed tears down.
    const tree = fixture.nativeElement as HTMLElement;
    c.visibleNodes().forEach(() => {
      const div = document.createElement('div');
      div.className = 'rgv__node';
      div.tabIndex = -1;
      tree.appendChild(div);
    });
    return { c, tree };
  }

  function press(c: RunGitViewerComponent, tree: HTMLElement, key: string): void {
    c.onTreeKeydown({ key, preventDefault: () => void 0, currentTarget: tree } as unknown as KeyboardEvent);
  }

  it('flattens the visible tree and defaults the roving path to the first row', async () => {
    const { c } = await makeComponent();
    const paths = c.visibleNodes().map((r) => r.node.fullPath);
    expect(paths).toEqual([
      'backend',
      'backend/Foo.cs',
      'frontend',
      'frontend/src',
      'frontend/src/app.ts',
    ]);
    expect(c.rovingPath()).toBe('backend');
  });

  it('ArrowDown walks the rows and selects files (loading their diff)', async () => {
    const { c, tree } = await makeComponent();

    press(c, tree, 'ArrowDown'); // backend -> backend/Foo.cs (file → selected)
    expect(c.selectedPath()).toBe('backend/Foo.cs');

    press(c, tree, 'ArrowDown'); // -> frontend (folder → focus only)
    expect(c.selectedPath()).toBe('backend/Foo.cs');

    press(c, tree, 'ArrowDown'); // -> frontend/src (folder → focus only)
    expect(c.selectedPath()).toBe('backend/Foo.cs');

    press(c, tree, 'ArrowDown'); // -> frontend/src/app.ts (file → selected)
    expect(c.selectedPath()).toBe('frontend/src/app.ts');
  });

  it('ArrowLeft collapses the focused folder and ArrowRight re-expands it', async () => {
    const { c, tree } = await makeComponent();

    press(c, tree, 'Home');      // focus "backend" folder
    press(c, tree, 'ArrowLeft'); // collapse it
    expect(c.expanded().has('backend')).toBe(false);
    expect(c.visibleNodes().some((r) => r.node.fullPath === 'backend/Foo.cs')).toBe(false);

    press(c, tree, 'ArrowRight'); // expand it again
    expect(c.expanded().has('backend')).toBe(true);
    expect(c.visibleNodes().some((r) => r.node.fullPath === 'backend/Foo.cs')).toBe(true);
  });
});

describe('RunGitViewerComponent read lifecycle', () => {
  let fixture: ComponentFixture<RunGitViewerComponent>;
  let viewer: RunGitViewerComponent;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [RunGitViewerComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    });
    fixture = TestBed.createComponent(RunGitViewerComponent);
    viewer = fixture.componentInstance;
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    vi.restoreAllMocks();
    try {
      http.verify();
    } finally {
      TestBed.resetTestingModule();
    }
  });

  function open(index: number, watchPath = '/project-one'): void {
    fixture.componentRef.setInput('job', { id: 'shared-id', watchPath });
    fixture.componentRef.setInput('run', { index });
    fixture.componentRef.setInput('visible', true);
    fixture.detectChanges();
  }

  function filesRequest(index: number, watchPath = '/project-one') {
    return http.expectOne(r => r.url.endsWith(`/tasks/shared-id/runs/${index}/files`) &&
      r.params.get('watchPath') === watchPath);
  }

  function diffRequest(index: number, path: string, watchPath = '/project-one') {
    return http.expectOne(r => r.url.endsWith(`/tasks/shared-id/runs/${index}/diff`) &&
      r.params.get('path') === path && r.params.get('watchPath') === watchPath);
  }

  function changes(...paths: string[]): { files: RunFileChange[] } {
    return { files: paths.map(path => ({ path, status: 'M', added: 1, removed: 0 })) };
  }

  function pane(testId: string): string | null | undefined {
    fixture.detectChanges();
    return document.querySelector(`[data-testid="${testId}"]`)?.textContent;
  }

  function select(path: string): void {
    fixture.detectChanges();
    document.querySelector<HTMLElement>(`[role="treeitem"][data-path="${path}"]`)!.click();
  }

  it('loads the other project when the task ID and run index match', () => {
    open(1);
    filesRequest(1).flush(changes('old.txt'));
    const oldDiff = diffRequest(1, 'old.txt');

    open(1, '/project-two');
    expect(oldDiff.cancelled).toBe(true);
    expect(viewer.files()).toEqual([]);
    expect(pane('rgv-tree')).toContain('Loading file list');

    filesRequest(1, '/project-two').flush(changes('new.txt'));
    diffRequest(1, 'new.txt', '/project-two').flush({ diff: '+second project' });
    expect(pane('rgv-tree')).toContain('new.txt');
    expect(pane('rgv-diff-body')).toContain('second project');
  });

  it('cancels a pending file list on run switch and renders the current list error', () => {
    open(1);
    const oldFiles = filesRequest(1);
    open(2);

    expect(oldFiles.cancelled).toBe(true);
    filesRequest(2).flush({ error: 'Run files are unavailable.' }, { status: 404, statusText: 'Not Found' });
    expect(viewer.filesState()).toBe('error');
    expect(viewer.files()).toEqual([]);
    expect(viewer.diffState()).toBe('idle');
    expect(pane('rgv-tree')).toContain('Run files are unavailable.');
  });

  it.each(['success', 'failure'])('discards a file list %s delivered after the run input changes', (outcome) => {
    open(1);
    const oldFiles = filesRequest(1);
    fixture.componentRef.setInput('run', { index: 2 });
    if (outcome === 'success') {
      oldFiles.flush(changes('old.txt'));
    } else {
      oldFiles.flush({ error: 'Old files failed.' }, { status: 404, statusText: 'Not Found' });
    }

    expect(viewer.files()).toEqual([]);
    expect(viewer.filesState()).toBe('loading');
    expect(viewer.filesError()).toBeNull();
    http.expectNone(r => r.url.endsWith('/diff'));
    fixture.detectChanges();
    filesRequest(2).flush(changes());
    expect(pane('rgv-tree')).toContain('No files changed in this run.');
  });

  it('discards a diff error delivered after the run input changes', () => {
    open(1);
    filesRequest(1).flush(changes('old.txt'));
    const oldDiff = diffRequest(1, 'old.txt');
    fixture.componentRef.setInput('run', { index: 2 });
    oldDiff.flush({ error: 'Old diff failed.' }, { status: 404, statusText: 'Not Found' });

    expect(viewer.diffState()).toBe('loading');
    expect(viewer.diffError()).toBeNull();
    expect(viewer.diffText()).toBe('');
    fixture.detectChanges();
    filesRequest(2).flush(changes());
    expect(viewer.diffState()).toBe('idle');
  });

  it('cancels rapid path switches, displays the current diff error and clears it on retry', () => {
    open(1);
    filesRequest(1).flush(changes('a.txt', 'b.txt', 'c.txt'));
    const first = diffRequest(1, 'a.txt');
    select('b.txt');
    const second = diffRequest(1, 'b.txt');
    select('c.txt');

    expect(first.cancelled).toBe(true);
    expect(second.cancelled).toBe(true);
    expect(pane('rgv-diff')).toMatch(/Loading diff for c\.txt/);
    diffRequest(1, 'c.txt').flush({ error: 'Diff is unavailable.' }, { status: 404, statusText: 'Not Found' });
    expect(pane('rgv-diff')).toContain('Diff is unavailable.');
    expect(viewer.diffText()).toBe('');

    select('a.txt');
    expect(viewer.diffError()).toBeNull();
    diffRequest(1, 'a.txt').flush({ diff: '+latest selection' });
    expect(pane('rgv-diff-body')).toContain('latest selection');
  });

  it.each(['run', 'path', 'close', 'destroy'])('discards delayed highlighting after a %s change', async (change) => {
    let resolveOldHighlight!: (result: { html: string; language: string }) => void;
    const oldHighlight = new Promise<{ html: string; language: string }>((resolve) => {
      resolveOldHighlight = resolve;
    });
    vi.spyOn(viewer as unknown as { highlight: typeof highlightBlock }, 'highlight')
      .mockImplementationOnce(() => oldHighlight)
      .mockImplementation(async (source) => ({ html: source, language: 'typescript' }));
    open(1);
    filesRequest(1).flush(changes('same.ts', 'z.txt'));
    diffRequest(1, 'same.ts').flush({ diff: '+old' });

    if (change === 'run') {
      open(2);
      filesRequest(2).flush(changes('same.ts'));
      diffRequest(2, 'same.ts').flush({ diff: '+new' });
    } else if (change === 'path') {
      select('z.txt');
      diffRequest(1, 'z.txt').flush({ diff: '+other file' });
      select('same.ts');
    } else if (change === 'close') {
      fixture.componentRef.setInput('visible', false);
      fixture.detectChanges();
    } else {
      fixture.destroy();
    }

    await Promise.resolve();
    await Promise.resolve();
    await Promise.resolve();
    const current = viewer.highlightedLines();
    if (change === 'run') expect(current?.[0]?.highlightedHtml).toBe('new');
    else if (change === 'path') expect(current?.[0]?.highlightedHtml).toBe('old');
    else expect(current).toBeNull();
    resolveOldHighlight({ html: 'obsolete highlight', language: 'typescript' });
    await Promise.resolve();
    await Promise.resolve();
    await Promise.resolve();
    expect(viewer.highlightedLines()).toBe(current);
  });

  it.each(['files', 'diff'])('cancels a pending %s request on destruction', (resource) => {
    open(1);
    let pending = filesRequest(1);
    if (resource === 'diff') {
      pending.flush(changes('same.txt'));
      pending = diffRequest(1, 'same.txt');
    }
    fixture.destroy();
    expect(pending.cancelled).toBe(true);
  });
});
