import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { describe, expect, it, vi } from 'vitest';
import { of } from 'rxjs';
import { By } from '@angular/platform-browser';
import { ConceptPreviewFrameComponent } from '../concept-preview-frame/concept-preview-frame.component';
import { ConceptPreviewWorkbenchComponent } from './concept-preview-workbench.component';
import { ProjectDocsService } from '../../../../services/project-docs.service';
import type { WorkbenchDocument } from '../../../../models/project-docs.model';

const DOCUMENT = {
  workbench: { id: 'export-retention', title: 'Export retention', entryPath: 'docs/export-retention/index.html', entryFormat: 'html' },
  html: '<p><a href="https://example.com/live">Live mockup</a></p>',
  branch: 'main', revision: null, workingTreeModified: false, fingerprint: null,
} as unknown as WorkbenchDocument;

const FILES = {
  workbenchId: 'export-retention', folder: 'docs/export-retention', items: [
    { path: 'index.html', repoPath: 'docs/export-retention/index.html', bytes: 10 },
    { path: 'mockups/detail.html', repoPath: 'docs/export-retention/mockups/detail.html', bytes: 15 },
    { path: 'mockups/list.html', repoPath: 'docs/export-retention/mockups/list.html', bytes: 20 },
  ],
};

async function mount(cardKey = 'demo::concept-card') {
  const docs = {
    getWorkbenchPreviews: vi.fn(() => of(FILES)),
    getWorkbenchPreviewSource: vi.fn(() => of('<h1>Export retention</h1>')),
  };
  TestBed.resetTestingModule();
  await TestBed.configureTestingModule({
    imports: [ConceptPreviewWorkbenchComponent],
    providers: [provideZonelessChangeDetection(), { provide: ProjectDocsService, useValue: docs }],
  }).compileComponents();
  const fixture = TestBed.createComponent(ConceptPreviewWorkbenchComponent);
  fixture.componentRef.setInput('projectName', 'Demo App');
  fixture.componentRef.setInput('document', DOCUMENT);
  fixture.componentRef.setInput('cardKey', cardKey);
  fixture.detectChanges();
  await fixture.whenStable();
  fixture.detectChanges();
  const host = fixture.nativeElement as HTMLElement;
  const all = (testId: string) => Array.from(host.querySelectorAll<HTMLElement>(`[data-testid="${testId}"]`));
  const settle = async () => { fixture.detectChanges(); await fixture.whenStable(); fixture.detectChanges(); };
  return { fixture, host, docs, all, settle };
}

describe('ConceptPreviewWorkbenchComponent', () => {
  it('lists the delivered files but the entry the report shows, the document link, and frames the first file sandboxed', async () => {
    const { docs, all } = await mount();

    expect(docs.getWorkbenchPreviews).toHaveBeenCalledWith('Demo App', 'export-retention');
    expect(all('concept-preview-option').map(option => option.getAttribute('data-preview-id')))
      .toEqual(['file:mockups/detail.html', 'file:mockups/list.html', 'url:https://example.com/live']);
    const frames = all('concept-preview-iframe') as HTMLIFrameElement[];
    expect(frames).toHaveLength(1);
    expect(frames[0].getAttribute('src')).toBe('/api/projects/Demo%20App/workbenches/export-retention/previews/mockups/detail.html');
    expect(all('concept-preview-address')[0].textContent).toContain('docs/export-retention/mockups/detail.html');
  });

  it('shows two frames side by side with their own selectors in compare mode', async () => {
    const { all, settle } = await mount();

    all('concept-preview-mode-compare')[0].click();
    await settle();

    const frames = all('concept-preview-frame');
    expect(frames.map(frame => frame.getAttribute('data-preview-id'))).toEqual(['file:mockups/detail.html', 'file:mockups/list.html']);
    const right = all('concept-preview-select-right')[0] as HTMLSelectElement;
    right.value = 'url:https://example.com/live';
    right.dispatchEvent(new Event('change'));
    await settle();

    expect(all('concept-preview-frame').map(frame => frame.getAttribute('data-preview-id')))
      .toEqual(['file:mockups/detail.html', 'url:https://example.com/live']);
    expect((all('concept-preview-select-left')[0] as HTMLSelectElement).value).toBe('file:mockups/detail.html');
  });

  it('sandboxes every frame without allow-same-origin, delivered, linked and session HTML alike', async () => {
    const { fixture, all, settle } = await mount();
    const component = fixture.componentInstance;

    component.setAddKind('file');
    component.addFile.set(new File(['<h1>Session draft</h1><script>document.title = "x"</script>'], 'draft.html', { type: 'text/html' }));
    await component.submitAdd(new Event('submit'));
    component.setCompare(true);
    component.select('left', 'url:https://example.com/live');
    component.select('right', component.previews().at(-1)!.id);
    await settle();

    const frames = all('concept-preview-iframe') as HTMLIFrameElement[];
    expect(frames).toHaveLength(2);
    for (const frame of frames) {
      expect(frame.getAttribute('sandbox')).toBe('allow-scripts');
      expect(frame.getAttribute('sandbox')).not.toContain('allow-same-origin');
    }
    expect(frames[1].srcdoc).toContain('<h1>Session draft</h1><script>');
    expect(frames[1].hasAttribute('src')).toBe(false);
  });

  it('adds a URL for the session only and refuses an address that is not https or a Studio path', async () => {
    const { fixture, all, settle } = await mount('demo::session-card');

    all('concept-preview-add-open')[0].click();
    await settle();
    all('concept-preview-add-kind-url')[0].click();
    await settle();
    const url = all('concept-preview-add-url')[0] as HTMLInputElement;
    url.value = 'http://example.com/plain';
    url.dispatchEvent(new Event('input'));
    all('concept-preview-add-form')[0].dispatchEvent(new Event('submit'));
    await settle();
    expect(all('concept-preview-add-error')[0].textContent).toContain('https:');

    url.value = 'https://example.com/draft';
    url.dispatchEvent(new Event('input'));
    all('concept-preview-add-form')[0].dispatchEvent(new Event('submit'));
    await settle();

    expect(all('concept-preview-option').map(option => option.getAttribute('data-preview-id')).at(-1)).toMatch(/^session:/);
    expect(all('concept-preview-frame')[0].getAttribute('data-preview-id')).toMatch(/^session:/);
    expect(fixture.componentInstance.adding()).toBe(false);
  });

  it('changes viewport and height, shows the source and restores a maximized frame on Esc', async () => {
    const { docs, all, settle } = await mount();

    all('concept-preview-viewport-390')[0].click();
    const height = all('concept-preview-height')[0] as HTMLInputElement;
    height.value = '800';
    height.dispatchEvent(new Event('input'));
    await settle();
    expect(all('concept-preview-stage')[0].style.height).toBe('800px');
    expect((all('concept-preview-iframe')[0].parentElement as HTMLElement).style.width).toBe('390px');

    const before = all('concept-preview-iframe')[0];
    all('concept-preview-reload')[0].click();
    await settle();
    expect(all('concept-preview-iframe')[0]).not.toBe(before);

    all('concept-preview-source')[0].click();
    await settle();
    expect(docs.getWorkbenchPreviewSource).toHaveBeenCalledWith('/api/projects/Demo%20App/workbenches/export-retention/previews/mockups/detail.html');
    expect(all('concept-preview-source-view')[0].textContent).toBe('<h1>Export retention</h1>');

    all('concept-preview-maximize')[0].click();
    await settle();
    expect(all('concept-preview-frame')[0].getAttribute('role')).toBe('dialog');
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    await settle();
    expect(all('concept-preview-frame')[0].hasAttribute('role')).toBe(false);
  });

  it('scales a fixed viewport wider than the stage down instead of scrolling sideways', async () => {
    const { fixture, all, settle } = await mount();
    const frame = fixture.debugElement.query(By.directive(ConceptPreviewFrameComponent)).componentInstance as ConceptPreviewFrameComponent;

    frame.stageWidth.set(720);
    all('concept-preview-viewport-1440')[0].click();
    await settle();

    const canvas = all('concept-preview-canvas')[0];
    expect(canvas.getAttribute('data-scale')).toBe('0.5');
    expect(canvas.style.width).toBe('720px');
    const scaler = all('concept-preview-iframe')[0].parentElement as HTMLElement;
    expect(scaler.style.width).toBe('1440px');
    expect(scaler.style.transform).toBe('scale(0.5)');
  });
});
