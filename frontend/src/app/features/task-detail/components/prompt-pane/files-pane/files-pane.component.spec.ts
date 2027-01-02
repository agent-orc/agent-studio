import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { FilesPaneComponent } from './files-pane.component';

/**
 * Generated start test: creates the component and renders it once. A failed
 * creation or a failed first render fails the test. Stub missing providers and
 * seed required inputs in this file.
 */
describe('FilesPaneComponent (smoke)', () => {
  it('reads a collapsed artifact only when opened and reuses its body', async () => {
    await TestBed.configureTestingModule({
      imports: [FilesPaneComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(),
        provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(FilesPaneComponent);
    fixture.componentRef.setInput('jobId', 'demo-job');
    fixture.componentRef.setInput('artifacts', [{ name: 'notes.txt', kind: 'other',
      sizeBytes: 12, mtime: '2026-11-05T00:00:00Z' }]);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectNone(r => r.url.includes('/files/notes.txt'));
    const root = fixture.nativeElement as HTMLElement;
    root.querySelector<HTMLElement>('[data-testid="file-card-expand-notes.txt"]')!.click();
    fixture.detectChanges();
    http.expectOne(r => r.url.includes('/files/notes.txt')).flush(utf8Buffer('Notes ready'));
    fixture.detectChanges();
    root.querySelector<HTMLElement>('[data-testid="file-card-notes.txt"] .file-card__head')!.click();
    fixture.detectChanges();
    root.querySelector<HTMLElement>('[data-testid="file-card-expand-notes.txt"]')!.click();
    fixture.detectChanges();
    http.expectNone(r => r.url.includes('/files/notes.txt'));
    http.verify();
  });

  it('reads a file on first activation, reuses it, and retries a failed read', async () => {
    await TestBed.configureTestingModule({
      imports: [FilesPaneComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(),
        provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(FilesPaneComponent);
    fixture.componentRef.setInput('jobId', 'demo-job');
    fixture.componentRef.setInput('active', false);
    fixture.componentRef.setInput('artifacts', [{ name: 'review.md', kind: 'codeReview',
      sizeBytes: 12, mtime: '2026-11-05T00:00:00Z' }]);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectNone(r => r.url.includes('/files/review.md'));

    fixture.componentRef.setInput('active', true);
    fixture.detectChanges();
    http.expectOne(r => r.url.includes('/files/review.md'))
      .flush(utf8Buffer('Unavailable'), { status: 503, statusText: 'Unavailable' });
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    expect(root.querySelector('[role="alert"]')?.textContent).toContain('Could not load this file');
    root.querySelector<HTMLElement>('[data-testid="file-card-retry-review.md"]')!.click();
    http.expectOne(r => r.url.includes('/files/review.md')).flush(utf8Buffer('# Review loaded'));
    fixture.componentRef.setInput('active', false);
    fixture.detectChanges();
    fixture.componentRef.setInput('active', true);
    fixture.detectChanges();
    http.expectNone(r => r.url.includes('/files/review.md'));
    http.verify();
  });

  it('compiles + instantiates without throwing', async () => {
    await TestBed.configureTestingModule({
      imports: [FilesPaneComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(FilesPaneComponent);
    fixture.detectChanges();
    expect(fixture.componentInstance).toBeTruthy();
  });

  it('moves file provenance and technical metadata into the details menu', async () => {
    await TestBed.configureTestingModule({
      imports: [FilesPaneComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(FilesPaneComponent);
    fixture.componentRef.setInput('jobId', 'demo-job');
    fixture.componentRef.setInput('watchPath', 'C:/projects/foo');
    fixture.componentRef.setInput('artifacts', [
      {
        name: 'code-review-2026-06-09T12-00-00Z.md',
        sizeBytes: 2048,
        mtime: '2026-06-09T12:00:00Z',
        kind: 'codeReview',
        generation: {
          file: 'code-review-2026-06-09T12-00-00Z.md',
          kind: 'code-review',
          model: 'claude-haiku-4-5',
          cli: 'claude',
          tokensIn: 100,
          tokensOut: 25,
          tokensTotal: 125,
          startedAt: '2026-06-09T11:59:58Z',
          endedAt: '2026-06-09T12:00:00Z',
          durationMs: 2000,
          stepId: 'code-review-step',
        },
      },
    ]);
    fixture.detectChanges();

    const http = TestBed.inject(HttpTestingController);
    http.expectOne((r) => r.url.includes('/api/tasks/demo-job/files/code-review-2026-06-09T12-00-00Z.md'))
      .flush(utf8Buffer('# Review\n'));
    fixture.detectChanges();

    const root = fixture.nativeElement as HTMLElement;
    expect(root.querySelector('[data-testid="file-card-model"]')?.textContent).toContain('claude-haiku-4-5');
    const disclosure = root.querySelector<HTMLDetailsElement>('.doc-details')!;
    expect(disclosure.open).toBe(false);
    root.querySelector<HTMLElement>('[data-testid="file-card-details-code-review-2026-06-09T12-00-00Z.md"]')!.click();
    fixture.detectChanges();
    expect(disclosure.open).toBe(true);
    const details = root.querySelector('[data-testid="file-card-details-menu"]');
    expect(details?.textContent).toContain('code-review-2026-06-09T12-00-00Z.md');
    expect(details?.textContent).toContain('2 KB');
    expect(details?.textContent).toContain('100 in · 25 out · 125 total');
    expect(details?.textContent).toContain('claude / claude-haiku-4-5');
    expect(root.querySelector('[data-testid="file-source-history"]')).toBeNull();
    http.verify();
  });

  it('opens technical document history only from the details menu', async () => {
    await TestBed.configureTestingModule({
      imports: [FilesPaneComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(FilesPaneComponent);
    fixture.componentRef.setInput('jobId', 'demo-job');
    fixture.componentRef.setInput('watchPath', '/workspace');
    fixture.componentRef.setInput('artifacts', [
      {
        name: 'code-review-grade.md',
        sizeBytes: 256,
        mtime: '2026-07-11T12:00:00Z',
        kind: 'codeReview',
      },
    ]);
    fixture.detectChanges();

    const http = TestBed.inject(HttpTestingController);
    http.expectOne((r) => r.url.includes('/api/tasks/demo-job/files/code-review-grade.md'))
      .flush(utf8Buffer('# Code review\n\nReadable outcome.'));
    fixture.detectChanges();

    const root = fixture.nativeElement as HTMLElement;
    expect(root.querySelector('[data-testid="file-source-history"]')).toBeNull();
    root.querySelector<HTMLElement>('[data-testid="file-card-details-code-review-grade.md"]')!.click();
    fixture.detectChanges();
    root.querySelector<HTMLButtonElement>('[data-testid="file-card-history-code-review-grade.md"]')!.click();
    fixture.detectChanges();

    expect(root.querySelector('[data-testid="file-source-history"]')).not.toBeNull();
    http.expectOne((r) => r.url.includes('/api/tasks/demo-job/files/code-review-grade.md/history'))
      .flush([]);
    fixture.detectChanges();
    http.verify();
  });

  it('keeps expansion state across artifact poll ticks and new files', async () => {
    await TestBed.configureTestingModule({
      imports: [FilesPaneComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(FilesPaneComponent);
    const prompt = {
      name: 'prompt.md',
      sizeBytes: 128,
      mtime: '2026-07-11T12:00:00Z',
      kind: 'prompt' as const,
    };
    fixture.componentRef.setInput('jobId', 'demo-job');
    fixture.componentRef.setInput('promptContent', '# Prompt');
    fixture.componentRef.setInput('artifacts', [prompt]);
    fixture.detectChanges();

    const root = fixture.nativeElement as HTMLElement;
    const promptHeader = root.querySelector<HTMLElement>('[data-testid="file-card-prompt.md"] .file-card__head')!;
    expect(promptHeader.getAttribute('aria-expanded')).toBe('false');
    promptHeader.click();
    fixture.detectChanges();
    expect(promptHeader.getAttribute('aria-expanded')).toBe('true');

    // A poll tick returns fresh objects for the same manifest.
    fixture.componentRef.setInput('artifacts', [{ ...prompt }]);
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="file-card-prompt.md"] .file-card__head')?.getAttribute('aria-expanded')).toBe('true');

    // A newly discovered file starts collapsed without disturbing prompt.md.
    const aspect = {
      name: 'aspect-code-quality.json',
      sizeBytes: 256,
      mtime: '2026-07-11T12:00:10Z',
      kind: 'aspect' as const,
      aspectName: 'code-quality',
    };
    fixture.componentRef.setInput('artifacts', [{ ...prompt }, aspect]);
    fixture.detectChanges();
    TestBed.inject(HttpTestingController)
      .expectOne((r) => r.url.includes('/api/tasks/demo-job/files/aspect-code-quality.json'))
      .flush(utf8Buffer('{"schemaVersion":1,"aspect":"code-quality","status":"pass","summary":"OK"}'));
    fixture.detectChanges();

    expect(root.querySelector('[data-testid="file-card-prompt.md"] .file-card__head')?.getAttribute('aria-expanded')).toBe('true');
    expect(root.querySelector('[data-testid="file-card-aspect-code-quality.json"] .file-card__head')?.getAttribute('aria-expanded')).toBe('true');
    TestBed.inject(HttpTestingController).verify();
  });

  it('shows only the header of the prompt below the full brief until it is opened or edited', async () => {
    await TestBed.configureTestingModule({
      imports: [FilesPaneComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(FilesPaneComponent);
    fixture.componentRef.setInput('briefFirst', true);
    fixture.componentRef.setInput('jobId', 'demo-job');
    fixture.componentRef.setInput('promptContent', '# Brief\n\nReaders see their loans.');
    fixture.detectChanges();

    const card = (fixture.nativeElement as HTMLElement).querySelector<HTMLElement>('[data-testid="file-card-prompt.md"]')!;
    expect(card.textContent).not.toContain('Readers see their loans.');
    expect(card.querySelector('[data-testid="file-card-prompt-edit"]')?.textContent).toContain('Edit prompt.md');
    card.querySelector<HTMLElement>('.file-card__head')!.click();
    fixture.detectChanges();
    expect(card.textContent).toContain('Readers see their loans.');
  });

  it('renders a structured card for an aspect-*.json artefact instead of raw JSON', async () => {
    await TestBed.configureTestingModule({
      imports: [FilesPaneComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(FilesPaneComponent);
    fixture.componentRef.setInput('jobId', 'demo-job');
    fixture.componentRef.setInput('artifacts', [
      {
        name: 'aspect-code-quality.json',
        sizeBytes: 512,
        mtime: '2026-07-09T19:21:03Z',
        kind: 'aspect',
        aspectName: 'code-quality',
      },
    ]);
    fixture.detectChanges();

    const http = TestBed.inject(HttpTestingController);
    const body = JSON.stringify({
      schemaVersion: 1,
      aspect: 'code-quality',
      status: 'concerns',
      summary: 'Dead helper left behind.',
      details: 'The new file duplicates `foo()`.',
      model: 'claude-haiku-4-5',
      tag: 'quality:concerns',
    });
    http.expectOne((r) => r.url.includes('/api/tasks/demo-job/files/aspect-code-quality.json'))
      .flush(utf8Buffer(body));
    fixture.detectChanges();

    const root = fixture.nativeElement as HTMLElement;
    // Structured card is rendered in the collapsed preview.
    const card = root.querySelector('[data-testid="aspect-json-card"]');
    expect(card).not.toBeNull();
    const badge = root.querySelector('[data-testid="aspect-json-status"]');
    expect(badge?.textContent?.trim()).toBe('concerns');
    expect(root.querySelector('[data-testid="aspect-json-summary"]')?.textContent)
      .toContain('Dead helper left behind.');
    // The raw JSON braces must NOT leak into the rendered card surface.
    expect(card?.textContent).not.toContain('"schemaVersion"');
    http.verify();
  });

  it('falls back to markdown rendering for a legacy aspect-*.md file', async () => {
    await TestBed.configureTestingModule({
      imports: [FilesPaneComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(FilesPaneComponent);
    fixture.componentRef.setInput('jobId', 'demo-job');
    fixture.componentRef.setInput('artifacts', [
      {
        name: 'aspect-code-quality.md',
        sizeBytes: 256,
        mtime: '2026-07-09T19:21:03Z',
        kind: 'aspect',
        aspectName: 'code-quality',
      },
    ]);
    fixture.detectChanges();

    const http = TestBed.inject(HttpTestingController);
    http.expectOne((r) => r.url.includes('/api/tasks/demo-job/files/aspect-code-quality.md'))
      .flush(utf8Buffer('---\naspect: code-quality\nstatus: pass\n---\n\n# Aspect'));
    fixture.detectChanges();

    const root = fixture.nativeElement as HTMLElement;
    // No structured card for a markdown twin — it renders through the markdown path.
    expect(root.querySelector('[data-testid="aspect-json-card"]')).toBeNull();
    http.verify();
  });

  it('routes aspect report links in a review grade through the document view', async () => {
    await TestBed.configureTestingModule({
      imports: [FilesPaneComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(FilesPaneComponent);
    fixture.componentRef.setInput('jobId', 'demo-job');
    fixture.componentRef.setInput('artifacts', []);
    fixture.detectChanges();

    let requested = '';
    fixture.componentInstance.documentRequested.subscribe((fileName) => requested = fileName);
    const link = document.createElement('a');
    link.href = 'aspect-code-quality.md';
    fixture.nativeElement.querySelector('.files-pane')?.append(link);
    link.click();

    expect(requested).toBe('aspect-code-quality.md');
    TestBed.inject(HttpTestingController).verify();
  });

  it('renders HTML in a script-enabled opaque-origin sandbox', async () => {
    await TestBed.configureTestingModule({
      imports: [FilesPaneComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(FilesPaneComponent);
    fixture.componentRef.setInput('jobId', 'demo-job');
    fixture.componentRef.setInput('artifacts', [
      {
        name: 'interactive-report.html',
        sizeBytes: 256,
        mtime: '2026-07-11T08:00:00Z',
        kind: 'other',
      },
    ]);
    fixture.detectChanges();

    const http = TestBed.inject(HttpTestingController);
    const html = '<button id="switch">Switch</button><script>document.body.dataset.ran="true"</script>';
    const root = fixture.nativeElement as HTMLElement;
    expect(root.querySelector('[data-testid="file-card-html-frame"]')).toBeNull();
    root.querySelector<HTMLElement>('[data-testid="file-card-interactive-report.html"] .file-card__head')!.click();
    fixture.detectChanges();
    http.expectOne((r) => r.url.includes('/api/tasks/demo-job/files/interactive-report.html'))
      .flush(utf8Buffer(html));
    fixture.detectChanges();

    const frame = root.querySelector<HTMLIFrameElement>('[data-testid="file-card-html-frame"]');
    expect(frame).not.toBeNull();
    expect(frame?.getAttribute('sandbox')).toBe('allow-scripts');
    expect(frame?.getAttribute('sandbox')).not.toContain('allow-same-origin');
    expect(frame?.getAttribute('srcdoc') ?? '').toContain('dataset.ran');
    expect(root.querySelector('[data-testid="file-card-html-isolation-chip"]')?.textContent)
      .toContain('interactive, isolated');
    http.verify();
  });

  it('clears cached HTML when switching tasks with the same file name', async () => {
    await TestBed.configureTestingModule({
      imports: [FilesPaneComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(FilesPaneComponent);
    const artifact = {
      name: 'interactive-report.html',
      sizeBytes: 256,
      mtime: '2026-07-11T08:00:00Z',
      kind: 'other' as const,
    };
    fixture.componentRef.setInput('jobId', 'first-job');
    fixture.componentRef.setInput('artifacts', [artifact]);
    fixture.detectChanges();

    const http = TestBed.inject(HttpTestingController);
    const root = fixture.nativeElement as HTMLElement;
    root.querySelector<HTMLElement>('[data-testid="file-card-interactive-report.html"] .file-card__head')!.click();
    fixture.detectChanges();
    http.expectOne((r) => r.url.includes('/api/tasks/first-job/files/interactive-report.html'))
      .flush(utf8Buffer('<h1>First task</h1>'));
    fixture.detectChanges();

    expect(root.querySelector<HTMLIFrameElement>('[data-testid="file-card-html-frame"]')?.getAttribute('srcdoc'))
      .toContain('First task');

    fixture.componentRef.setInput('jobId', 'second-job');
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="file-card-html-frame"]')).toBeNull();
    root.querySelector<HTMLElement>('[data-testid="file-card-interactive-report.html"] .file-card__head')!.click();
    fixture.detectChanges();
    http.expectOne((r) => r.url.includes('/api/tasks/second-job/files/interactive-report.html'))
      .flush(utf8Buffer('<h1>Second task</h1>'));
    fixture.detectChanges();

    const secondFrame = root.querySelector<HTMLIFrameElement>('[data-testid="file-card-html-frame"]');
    expect(secondFrame?.getAttribute('srcdoc')).toContain('Second task');
    expect(secondFrame?.getAttribute('srcdoc')).not.toContain('First task');
    http.verify();
  });
});

function utf8Buffer(value: string): ArrayBuffer {
  const bytes = new TextEncoder().encode(value);
  const buffer = new ArrayBuffer(bytes.byteLength);
  new Uint8Array(buffer).set(bytes);
  return buffer;
}
