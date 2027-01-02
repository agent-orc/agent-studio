import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import type { TaskInfo } from '../../../../../models/task.model';
import { CardFocusService } from '../../../../../services/card-focus.service';
import type { GitFileChange } from '../../../../git';
import { CardFocusService as CardChatFocusService } from '../../../state/card-focus.service';
import { GitPaneService } from '../../../services/git-pane.service';
import { CodeBrowserComponent } from './code-browser.component';

const SHA = 'a'.repeat(40);
const commit = { sha: SHA, shortSha: 'aaaaaaa', message: 'feat: card', filesChanged: 1, files: [], at: '2026-12-28T04:33:00Z' };
const files: (GitFileChange & { oldPath?: string })[] = [
  { path: 'src/card.ts', status: 'M', added: 1200, removed: 1 },
  { path: 'src/fresh.ts', status: 'A', added: 2, removed: 0 },
  { path: 'src/gone.ts', status: 'D', added: 0, removed: 100 },
  { path: 'src/moved.ts', oldPath: 'src/before.ts', status: 'R', added: 1, removed: 0 },
  { path: 'logo.png', status: 'M', added: 0, removed: 0, binary: true },
  { path: 'docs/guide.md', status: 'M', added: 3, removed: 0 },
];
const DIFF = 'diff --git a/x b/x\n@@ -1,2 +1,2 @@\n one\n-two\n+TWO\n';

describe('CodeBrowserComponent', () => {
  let fixture: ComponentFixture<CodeBrowserComponent>;
  let git: GitPaneService;
  let http: HttpTestingController;

  const open = (hash: string, change: object = {}): void => {
    history.replaceState(null, '', `#/tasks/AGT-1/code${hash}`);
    git.setJob({ id: 'card', watchPath: '/wp', commits: [commit], commit } as unknown as TaskInfo);
    fixture = TestBed.createComponent(CodeBrowserComponent);
    fixture.componentRef.setInput('task', 'AGT-1');
    fixture.componentRef.setInput('project', 'PROJ-1');
    answer('/commits/files', { files, headSha: SHA, ...change });
  };
  const answer = (suffix: string, body: object, options?: { status: number; statusText: string }): void => {
    fixture.detectChanges();
    http.expectOne(request => request.url.endsWith(suffix)).flush(body, options);
    TestBed.tick();
    fixture.detectChanges();
  };
  const all = (id: string): HTMLElement[] => [...fixture.nativeElement.querySelectorAll(`[data-testid="${id}"]`)];
  const text = (id: string): string | null => all(id)[0]?.textContent?.replace(/\s+/g, ' ').trim() ?? null;
  const click = (id: string): void => { all(id)[0].click(); fixture.detectChanges(); };

  beforeEach(() => {
    TestBed.configureTestingModule({ imports: [CodeBrowserComponent], providers: [GitPaneService,
      provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])] });
    git = TestBed.inject(GitPaneService);
    http = TestBed.inject(HttpTestingController);
  });
  afterEach(() => history.replaceState(null, '', location.pathname));

  it('shows the counts and sums of the card and leaves out facts that were not measured', async () => {
    open('');
    answer('/commits/diff', { diff: DIFF });
    expect(text('code-view-files')).toBe('Files 6');
    expect(text('code-view-commits')).toBe('Commits 1');
    expect(text('code-sums')).toBe('+1,206 −101 lines');
    expect(text('code-file-name')).toBe('card.ts src');
    answer('/code-quality/files', { measured: false });
    answer('/code-quality/coverage', { measured: true, files: [] });
    await fixture.whenStable();
    expect(text('code-facts')).toBe('+1,200 −1 lines Changes Whole file');
    expect(text('code-landed')).toBeNull();
  });

  it('names what was measured and the measured commit', async () => {
    open('/files/src/card.ts');
    answer('/commits/diff', { diff: DIFF });
    answer('/code-quality/files', { measured: true, commit: 'b'.repeat(40), path: ['src/card.ts'], changes: [1], usedByCount: [7] });
    answer('/code-quality/coverage', { measured: true, files: [{ path: 'src/card.ts', counts: { lines: { covered: 147, total: 148 } } }] });
    await fixture.whenStable();
    fixture.detectChanges();
    expect(text('code-coverage')).toBe('99 % of 148 lines have a test');
    expect(text('code-changes')).toBe('1 change in 60 days');
    expect(text('code-used-by')).toBe('used by 7 files');
  });

  it.each([
    ['src/fresh.ts', 'new', 0], ['src/gone.ts', 'deleted', 0], ['src/moved.ts', 'moved from src/before.ts', 2],
  ])('marks %s as %s', (path, mark, modes) => {
    open(`/files/${path}`);
    answer('/commits/diff', { diff: DIFF });
    expect(text('code-mark')).toBe(mark);
    expect(fixture.componentInstance.state.modes()).toHaveLength(modes);
    expect(all('code-line')).toHaveLength(3);
  });

  it('says why a binary file, a too large diff and a too large file have no lines', () => {
    open('/files/logo.png');
    answer('/commits/diff', { diff: '' });
    expect(text('code-reason')).toBe('This is a binary file, so there is no text to show.');
    fixture.componentInstance.state.open('src/card.ts');
    answer('/commits/diff', { diff: '', emptyReason: 'The diff is over the size limit' });
    expect(text('code-reason')).toBe('The diff is over the size limit.');
    click('code-mode-whole');
    answer(`/commits/${SHA}/file`, { error: 'File content exceeds the history limit.' }, { status: 413, statusText: 'Too large' });
    expect(text('code-reason')).toContain('File content exceeds the history limit.');
  });

  it('opens the line of the address in the whole file and gives it to the chat', () => {
    open('/files/src/card.ts?line=3');
    answer('/commits/diff', { diff: DIFF });
    answer(`/commits/${SHA}/file`, { content: 'one\nTWO\nthree\n', isBinary: false });
    expect(text('code-selected-line')).toContain('Line 3 is selected.');
    expect(location.hash).toBe('#/tasks/AGT-1/code/files/src/card.ts?line=3&show=whole');
    TestBed.tick();
    expect(TestBed.inject(CardFocusService).focus()).toMatchObject({ task: 'AGT-1', path: 'src/card.ts', line: '3', commit: SHA });
    click('code-clear-line');
    TestBed.tick();
    expect(TestBed.inject(CardFocusService).focus()).toBeNull();
  });

  it('tells the chat beside the card which file or line the person chose', () => {
    const chat = TestBed.inject(CardChatFocusService);
    chat.showCard({ taskKey: 'AGT-1', tab: 'code' } as Parameters<CardChatFocusService['showCard']>[0]);
    open('');
    answer('/commits/diff', { diff: DIFF });
    expect(chat.focus()).toEqual({ kind: 'tab', tab: 'code' });

    const { state } = fixture.componentInstance;
    state.open('src/card.ts');
    TestBed.tick();
    expect(chat.focus()).toMatchObject({ kind: 'file', tab: 'code', path: 'src/card.ts' });
    state.selectLine({ side: 'new', number: 2 });
    TestBed.tick();
    expect(chat.focus()).toEqual({ kind: 'line', tab: 'code', path: 'src/card.ts', line: 2, commit: SHA });
    state.selectLine({ side: 'old', number: 2 });
    TestBed.tick();
    expect(chat.focus()).toMatchObject({ kind: 'file', path: 'src/card.ts' });

    chat.askAboutWholeCard();
    state.open('src/card.ts');
    expect(chat.focus()).toMatchObject({ kind: 'file', path: 'src/card.ts' });
  });

  it('keeps the subject of the chat when the tab opens a file by itself or the mode changes', async () => {
    const chat = TestBed.inject(CardChatFocusService);
    chat.showCard({ taskKey: 'AGT-1', tab: 'code' } as Parameters<CardChatFocusService['showCard']>[0]);
    open('/structure');
    http.match(request => request.url.endsWith('/code-structure')).forEach(request => request.flush({ delivery: 'ready',
      parts: [{ id: 'web', name: 'Web' }], files: [{ path: 'src/card.ts', part: 'web' }, { path: 'src/moved.ts', part: 'web' }] }));
    await new Promise(resolve => setTimeout(resolve));
    const { state } = fixture.componentInstance;
    const tab = { kind: 'tab', tab: 'code' };
    const subjectAfter = (act: () => void): unknown => { act(); TestBed.tick(); return chat.focus(); };

    expect(subjectAfter(() => state.openPart('web'))).toEqual(tab);
    expect(location.hash).toBe('#/tasks/AGT-1/code/files/src/card.ts?part=web');
    expect(subjectAfter(() => state.showMode('whole'))).toEqual(tab);
    // A reload reads the same history entry.
    expect(subjectAfter(() => window.dispatchEvent(new PopStateEvent('popstate')))).toEqual(tab);
    expect(subjectAfter(() => state.openPart(null))).toEqual(tab);
    expect(subjectAfter(() => state.show('files'))).toEqual(tab);

    // A click on the file that is open already is a choice.
    expect(subjectAfter(() => state.open('src/card.ts'))).toMatchObject({ kind: 'file', path: 'src/card.ts' });
    expect(subjectAfter(() => state.showMode('whole'))).toMatchObject({ kind: 'file', path: 'src/card.ts' });
    chat.askAboutWholeCard();
    expect(subjectAfter(() => state.showMode('changes'))).toBeNull();
    expect(subjectAfter(() => state.selectLine({ side: 'new', number: 2 }))).toMatchObject({ kind: 'line', line: 2 });
    expect(subjectAfter(() => state.openPart('web'))).toEqual(tab);
  });

  it('names the card whose repair brought the files to develop', () => {
    open('', { landed: { sha: 'c'.repeat(40), branch: 'develop', repairKey: 'AGT-5631' } });
    expect(text('code-landed')).toBe('On develop through AGT-5631');
  });

  it('limits the list to the files of the part in the address, and drops an unknown part', async () => {
    const structure = { delivery: 'ready', parts: [{ id: 'server/src/Git', name: 'Git' }],
      files: [{ path: 'src/fresh.ts', part: 'server/src/Git' }, { path: 'src/card.ts', part: 'server/src/Other' }] };
    open('/files/src/fresh.ts?part=server%2Fsrc%2FGit');
    http.expectOne(request => request.url.endsWith('/code-structure')).flush(structure);
    await new Promise(resolve => setTimeout(resolve));
    fixture.detectChanges();
    expect(text('code-part-note')).toContain('Files of Git');
    expect(all('git-tree-file').map(row => row.dataset['path'])).toEqual(['src/fresh.ts']);
    click('code-part-all');
    expect(all('git-tree-file')).toHaveLength(6);
    fixture.componentInstance.state.openPart('server/src/Gone');
    fixture.detectChanges();
    expect(all('git-tree-file')).toHaveLength(6);
    expect(all('code-part-note')).toHaveLength(0);
  });

  it('lists the commits with their kind, and one opens its files', () => {
    open('/commits');
    answer('/commits', { commits: [{ sha: SHA, shortSha: 'aaaaaaa', subject: 'merge develop', kind: 'joined',
      authorDateUtc: '2026-12-28T04:33:00Z', filesChanged: 40, added: 3000, removed: 20 }] });
    expect(text('code-commit-row')).toContain('Joined with develop');
    expect(text('code-commit-row')).toContain('+3,000 −20');
    fixture.nativeElement.querySelector('[data-testid="code-commit-row"] button').click();
    answer(`/commits/${SHA}/files`, { sha: SHA, files: [files[0]] });
    expect(text('code-commit-note')).toContain('Files of commit aaaaaaa');
    expect(text('code-view-files')).toBe('Files 6');
  });

  it('keeps the count and the sums of the card when an address with a commit is opened', () => {
    history.replaceState(null, '', `#/tasks/AGT-1/code/files?commit=${SHA}`);
    git.setJob({ id: 'card', watchPath: '/wp', commits: [commit], commit } as unknown as TaskInfo);
    fixture = TestBed.createComponent(CodeBrowserComponent);
    fixture.componentRef.setInput('task', 'AGT-1');
    fixture.componentRef.setInput('project', 'PROJ-1');
    answer(`/commits/${SHA}/files`, { sha: SHA, files: [files[1]] });
    answer('/commits/files', { files, headSha: SHA });
    expect(text('code-commit-note')).toContain('Files of commit aaaaaaa');
    expect(text('code-view-files')).toBe('Files 6');
    expect(text('code-sums')).toBe('+1,206 −101 lines');
    expect(text('code-file-name')).toBe('fresh.ts src');
  });

  it('does not take the file of the address to the next card', () => {
    open('/files/src/fresh.ts');
    expect(text('code-file-name')).toBe('fresh.ts src');
    history.replaceState(null, '', '#/tasks/AGT-2/code');
    git.setJob({ id: 'next', watchPath: '/wp', commits: [commit], commit } as unknown as TaskInfo);
    fixture.componentRef.setInput('task', 'AGT-2');
    answer('/next/commits/files', { files, headSha: SHA });
    expect(text('code-file-name')).toBe('card.ts src');
  });
});
