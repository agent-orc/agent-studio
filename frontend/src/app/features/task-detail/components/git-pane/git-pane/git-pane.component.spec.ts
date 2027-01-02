import { computed, signal } from '@angular/core';
import { describe, expect, it, beforeEach } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { GitPaneComponent } from './git-pane.component';
import { GitPaneService } from '../../../services/git-pane.service';
import { LayoutPanesService } from '../../../services/layout-panes.service';
import type { GitFileChange, GitStatus, TaskCommitDetail, TaskCommitInfo, TaskProvenanceView } from '../../../../git';
import type { CodeReviewListEntry } from '../../../../../services/task.service';
import { formatCompactDateTime, formatTime } from '../../../../../services/format.util';

const commits: TaskCommitInfo[] = [
  {
    sha: '1111111111111111111111111111111111111111',
    shortSha: '1111111',
    message: 'First commit',
    filesChanged: 1,
    files: ['src/one.ts'],
    at: '2026-06-08T10:00:00Z',
    attribution: 'automatic',
    confidence: 0.9,
  },
  {
    sha: '2222222222222222222222222222222222222222',
    shortSha: '2222222',
    message: 'Second commit',
    filesChanged: 1,
    files: ['src/two.ts'],
    at: '2026-06-09T10:00:00Z',
    attribution: 'automatic',
    confidence: 0.95,
  },
];

const files: GitFileChange[] = [
  {
    path: 'src/one.ts',
    status: 'M',
    added: 3,
    removed: 1,
  },
];

function makeGitPaneMock(options?: {
  codeReviews?: CodeReviewListEntry[];
}) {
  const selectedCommitSha = signal<string | null>(null);
  const commitChain = signal<TaskCommitInfo[]>(commits);
  const commitFiles = signal<GitFileChange[]>(files);
  const commitDetail = signal<TaskCommitDetail | null>(null);
  const codeReviews = signal<CodeReviewListEntry[]>(options?.codeReviews ?? []);

  // Require every public member while retaining writable fixture signals.
  // New service state must be supplied here before the spec can compile.
  return {
    viewMode: signal<'commit' | 'worktree'>('commit'),
    commitChain,
    activeCommitChain: computed(() => commitChain()),
    selectedCommitSha,
    selectedDiffPath: signal<string | null>('src/one.ts'),
    diffText: signal(''),
    loading: signal(false),
    status: signal<GitStatus | null>(null),
    provenance: signal<TaskProvenanceView | null>(null),
    // Default to "resolved" so these render tests don't paint the AGT-2006
    // landed-status skeleton over their expectations; a dedicated case flips
    // it to false to assert the loading placeholder.
    provenanceLoaded: signal<boolean>(true),
    provenanceLoading: signal(false),
    diffState: signal<ReturnType<GitPaneService['diffState']>>('loaded'),
    diffReason: signal<string | null>(null),
    retryDiff: () => undefined,
    fileContent: signal<string | null>(null),
    fileLoading: signal(false),
    fileError: signal<string | null>(null),
    fileIsBinary: signal(false),
    loadFile: () => undefined,
    openFile: () => undefined,
    files: computed(() => commitFiles()),
    change: signal<ReturnType<GitPaneService['change']>>(null),
    commitRecords: signal<ReturnType<GitPaneService['commitRecords']>>([]),
    commitRecordsState: signal<ReturnType<GitPaneService['commitRecordsState']>>('idle'),
    loadCommitRecords: () => undefined,
    shownCommit: computed(() => commitChain().find(commit => commit.sha === selectedCommitSha()) ?? null),
    // These fixtures already have file data, so the read has completed.
    commitFilesState: signal<ReturnType<GitPaneService['commitFilesState']>>('loaded'),
    commitFiles,
    commitDetail,
    codeReviews,
    // Mirrors the real service computed: the newest review whose reviewed
    // commit matches the shown commit's SHA (prefix-tolerant), else null.
    commitReview: computed<CodeReviewListEntry | null>(() => {
      const sha = commitDetail()?.commit?.sha ?? null;
      if (!sha) return null;
      return (
        codeReviews().find(
          (r) => !!r.commit && (sha === r.commit || sha.startsWith(r.commit) || r.commit.startsWith(sha)),
        ) ?? null
      );
    }),
    isAggregate: computed(() => commitChain().length > 1 && selectedCommitSha() === null),
    selectAllCommits: () => selectedCommitSha.set(null),
    selectChainCommit: (sha: string) => {
      const entry = commitChain().find(c => c.sha === sha) ?? null;
      selectedCommitSha.set(sha);
      commitDetail.set(entry ? { commit: entry, files } : null);
    },
    selectDiffPath: () => undefined,
    retryCommitFiles: () => undefined,
    refresh: () => undefined,
    commitMessage: signal(''),
    committing: signal(false),
    generatingMsg: signal(false),
    startAutoRefresh: () => undefined,
    stopAutoRefresh: () => undefined,
    ngOnDestroy: () => undefined,
    setJob: () => undefined,
    loadCodeReviews: () => undefined,
    loadProvenance: () => undefined,
    ensureProvenance: () => undefined,
    generateCommitMessage: () => undefined,
    commit: () => undefined,
    openInVsCode: () => undefined,
  } satisfies Pick<GitPaneService, keyof GitPaneService>;
}

function makeReview(overrides?: Partial<CodeReviewListEntry>): CodeReviewListEntry {
  return {
    fileName: 'code-review-2026-06-09.md',
    verdict: 'pass',
    summary: 'No blocking issues found.',
    model: 'claude-opus-4-8',
    cliType: 'claude',
    commit: commits[1].sha,
    runAt: '2026-06-09T11:00:00Z',
    ...overrides,
  };
}

describe('GitPaneComponent', () => {
  beforeEach(() => {
    localStorage.removeItem('taskboard.gitPane.commitGroupCollapsed');
    localStorage.removeItem('taskboard.gitPane.headCollapsed');
  });

  function mountGit(git: ReturnType<typeof makeGitPaneMock>) {
    return TestBed.configureTestingModule({
      imports: [GitPaneComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        { provide: GitPaneService, useValue: git },
        LayoutPanesService,
      ],
    }).compileComponents();
  }

  it('renders the multi-commit group collapsed by default without a duplicate aggregate header', async () => {
    const git = makeGitPaneMock();
    await TestBed.configureTestingModule({
      imports: [GitPaneComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        { provide: GitPaneService, useValue: git },
        LayoutPanesService,
      ],
    }).compileComponents();

    const fixture = TestBed.createComponent(GitPaneComponent);
    fixture.componentRef.setInput('isActiveJob', true);
    fixture.detectChanges();

    const root = fixture.nativeElement as HTMLElement;
    const toggle = root.querySelector<HTMLElement>('[data-testid="git-commit-group-toggle"]');
    expect(toggle?.getAttribute('aria-expanded')).toBe('false');
    expect(root.querySelector('[data-testid="git-commit-chain"]')).toBeNull();
    expect(root.querySelector('[data-testid="git-commit-aggregate-header"]')).toBeNull();
    expect(root.textContent).toContain('All 2 commits');
  });

  it('shows one aggregate selector when the commit group is expanded', async () => {
    const git = makeGitPaneMock();
    await TestBed.configureTestingModule({
      imports: [GitPaneComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        { provide: GitPaneService, useValue: git },
        LayoutPanesService,
      ],
    }).compileComponents();

    const fixture = TestBed.createComponent(GitPaneComponent);
    fixture.componentRef.setInput('isActiveJob', true);
    fixture.detectChanges();

    const root = fixture.nativeElement as HTMLElement;
    root.querySelector<HTMLButtonElement>('[data-testid="git-commit-group-toggle"]')?.click();
    fixture.detectChanges();

    expect(root.querySelector('[data-testid="git-commit-chain"]')).not.toBeNull();
    expect(root.querySelector('[data-testid="git-commit-chain-all"]')?.textContent).toContain('All 2 commits');
    expect(root.querySelector('[data-testid="git-commit-aggregate-header"]')).toBeNull();
  });

  it('shows compact date and time so commit rows from different days are distinguishable', async () => {
    const git = makeGitPaneMock();
    await TestBed.configureTestingModule({
      imports: [GitPaneComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        { provide: GitPaneService, useValue: git },
        LayoutPanesService,
      ],
    }).compileComponents();

    const fixture = TestBed.createComponent(GitPaneComponent);
    fixture.componentRef.setInput('isActiveJob', true);
    fixture.detectChanges();

    const root = fixture.nativeElement as HTMLElement;
    root.querySelector<HTMLButtonElement>('[data-testid="git-commit-group-toggle"]')?.click();
    fixture.detectChanges();

    const meta = root.querySelectorAll<HTMLElement>('[data-testid="git-commit-chain-meta"]');
    const firstTimeOnly = formatTime(commits[0].at);
    const secondTimeOnly = formatTime(commits[1].at);
    expect(meta).toHaveLength(2);
    expect(meta[0].textContent?.trim()).toBe(`1f · ${formatCompactDateTime(commits[0].at)}`);
    expect(meta[1].textContent?.trim()).toBe(`1f · ${formatCompactDateTime(commits[1].at)}`);
    expect(firstTimeOnly).toBe(secondTimeOnly);
    expect(meta[0].textContent?.trim()).not.toBe(`1f · ${firstTimeOnly}`);
    expect(meta[1].textContent?.trim()).not.toBe(`1f · ${secondTimeOnly}`);
    expect(meta[0].textContent).not.toBe(meta[1].textContent);
  });

  it('shows a landed-status skeleton while provenance is still loading, then the ladder (AGT-2006)', async () => {
    const git = makeGitPaneMock();
    git.provenanceLoaded.set(false);
    await mountGit(git);

    const fixture = TestBed.createComponent(GitPaneComponent);
    fixture.componentRef.setInput('isActiveJob', true);
    fixture.detectChanges();

    const root = fixture.nativeElement as HTMLElement;
    // Loading: the skeleton placeholder stands in for the ladder.
    expect(root.querySelector('[data-testid="git-landed-ladder-loading"]')).not.toBeNull();
    expect(root.querySelector('[data-testid="git-landed-ladder"]')).toBeNull();

    // Provenance resolves -> the real ladder replaces the skeleton.
    git.provenance.set({
      branch: 'task/demo-task',
      base: 'base0000',
      transitions: [],
      merge: null,
      landedState: 'merged-to-develop',
      ladder: {
        branch: 'task/demo-task',
        branchTip: 'tip00000',
        integrationBranch: 'develop',
        integrationHead: 'devhead0',
        mergedToIntegration: true,
        releaseBranch: 'main',
        releaseHead: 'mainhead',
        releasedToRelease: false,
      },
      commits: [],
    } as TaskProvenanceView);
    git.provenanceLoaded.set(true);
    fixture.detectChanges();

    expect(root.querySelector('[data-testid="git-landed-ladder-loading"]')).toBeNull();
    expect(root.querySelector('[data-testid="git-landed-ladder"]')).not.toBeNull();
  });

  it('renders a code-review rating badge on the commit line and jumps to the review on click (AGT-1995)', async () => {
    const git = makeGitPaneMock({ codeReviews: [makeReview({ verdict: 'concerns', summary: 'Two nits worth a look.' })] });
    await TestBed.configureTestingModule({
      imports: [GitPaneComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        { provide: GitPaneService, useValue: git },
        LayoutPanesService,
      ],
    }).compileComponents();

    const fixture = TestBed.createComponent(GitPaneComponent);
    fixture.componentRef.setInput('isActiveJob', true);
    // Pin the view to a single commit so the commit line (and its badge) render.
    git.selectChainCommit(commits[1].sha);
    fixture.detectChanges();

    const root = fixture.nativeElement as HTMLElement;
    const badge = root.querySelector<HTMLButtonElement>('[data-testid="git-commit-review-badge"]');
    expect(badge).not.toBeNull();
    expect(badge?.getAttribute('data-verdict')).toBe('concerns');
    expect(badge?.textContent).toContain('Concerns');
    expect(badge?.querySelector('[data-testid="git-commit-review-state"]')?.getAttribute('data-tone')).toBe('warning');

    // Clicking asks the shared layout service to open the Review pane on its
    // Code Review tab (AGT-5021).
    const layout = TestBed.inject(LayoutPanesService);
    badge?.click();
    expect(layout.requestedPromptTab()).toBe('code-review');
    expect(layout.requestedPane()).toBe('team');
  });

  it('shows no rating badge when no review matches the shown commit (AGT-1995)', async () => {
    const git = makeGitPaneMock({ codeReviews: [makeReview({ commit: 'deadbeefdeadbeefdeadbeefdeadbeefdeadbeef' })] });
    await TestBed.configureTestingModule({
      imports: [GitPaneComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        { provide: GitPaneService, useValue: git },
        LayoutPanesService,
      ],
    }).compileComponents();

    const fixture = TestBed.createComponent(GitPaneComponent);
    fixture.componentRef.setInput('isActiveJob', true);
    git.selectChainCommit(commits[1].sha);
    fixture.detectChanges();

    const root = fixture.nativeElement as HTMLElement;
    expect(root.querySelector('[data-testid="git-commit-review-badge"]')).toBeNull();
  });

  it('collapses the whole commit-meta head with one toggle and remembers the state', async () => {
    const git = makeGitPaneMock();
    await mountGit(git);

    const fixture = TestBed.createComponent(GitPaneComponent);
    fixture.componentRef.setInput('isActiveJob', true);
    fixture.detectChanges();

    const root = fixture.nativeElement as HTMLElement;
    // Expanded by default: the head toggle and the commit group are present.
    const head = root.querySelector<HTMLButtonElement>('[data-testid="git-head-collapse-toggle"]');
    expect(head).not.toBeNull();
    expect(head?.getAttribute('aria-expanded')).toBe('true');
    expect(root.querySelector('[data-testid="git-commit-group"]')).not.toBeNull();

    head?.click();
    fixture.detectChanges();

    // Collapsed: the meta block is gone, only the compact summary strip stays.
    expect(fixture.componentInstance.headCollapsed()).toBe(true);
    expect(head?.getAttribute('aria-expanded')).toBe('false');
    expect(root.querySelector('[data-testid="git-commit-group"]')).toBeNull();
    expect(root.querySelector('[data-testid="git-head-summary"]')).not.toBeNull();
    expect(localStorage.getItem('taskboard.gitPane.headCollapsed')).toBe('1');
  });
});
