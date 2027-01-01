import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { of, Subject } from 'rxjs';
import { describe, expect, it } from 'vitest';
import { RetentionService } from '../../services/retention.service';
import { ArchivedFilesManifestComponent } from './archived-files-manifest.component';

describe('ArchivedFilesManifestComponent', () => {
  it('ignores an archive read that finishes after the task was restored', () => {
    const pending = new Subject<{ state: string; stages: [] }>();
    const retention = { restoredTaskId: signal<string | null>(null), getManifest: () => pending };
    TestBed.configureTestingModule({
      imports: [ArchivedFilesManifestComponent],
      providers: [provideZonelessChangeDetection(), { provide: RetentionService, useValue: retention }],
    });
    const fixture = TestBed.createComponent(ArchivedFilesManifestComponent);
    fixture.componentRef.setInput('jobId', '1');
    fixture.componentRef.setInput('archived', true);
    fixture.detectChanges();
    retention.restoredTaskId.set('1');
    fixture.detectChanges();
    pending.next({ state: 'cold', stages: [] });
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="archived-files-manifest"]')).toBeNull();
  });

  it('lists archived names, sizes, hashes, and the hot-excerpt explanation', async () => {
    const retention = { restoredTaskId: signal<string | null>(null), getManifest: () => of({ taskId: '1', taskKey: 'DEM-1', project: 'Demo', archivedAt: '', state: 'cold', totalBytes: 42, restoredAt: null, tombstonedAt: null, stages: [{ stage: 1, archivedAt: '', payloadPath: '', payloadSha256: '', totalBytes: 42, files: [{ name: 'cli-output.log', size: 42, sha256: 'abc123' }], policyVersion: 1, archivedBy: 'operator' }] }) };
    await TestBed.configureTestingModule({ imports: [ArchivedFilesManifestComponent], providers: [provideZonelessChangeDetection(), { provide: RetentionService, useValue: retention }] }).compileComponents();
    const fixture = TestBed.createComponent(ArchivedFilesManifestComponent);
    fixture.componentRef.setInput('jobId', '1'); fixture.componentRef.setInput('archived', true); fixture.detectChanges(); await fixture.whenStable(); fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('cli-output.log');
    expect(fixture.nativeElement.textContent).toContain('abc123');
    expect(fixture.nativeElement.textContent).toContain('Hot Markdown excerpts appear below');
    const state = fixture.nativeElement.querySelector('[data-testid="archived-files-manifest-state"]') as HTMLElement;
    expect(state.dataset['tone']).toBe('info');
    expect(state.textContent?.trim()).toBe('cold');
  });
});
