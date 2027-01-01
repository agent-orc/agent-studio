import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { of, Subject } from 'rxjs';
import { describe, expect, it } from 'vitest';
import { RetentionService } from '../../services/retention.service';
import { ArchivedTaskNoticeComponent } from './archived-task-notice.component';

const manifest = { taskId: 'task-1', taskKey: 'DEM-1', project: 'Demo', archivedAt: '2026-09-06T12:00:00Z', state: 'cold', totalBytes: 2048, restoredAt: null, tombstonedAt: null, stages: [] };

describe('ArchivedTaskNoticeComponent', () => {
  function render(retention: Partial<RetentionService>, lane = '7-archive', archiveState: string | null = null) {
    TestBed.configureTestingModule({
      imports: [ArchivedTaskNoticeComponent],
      providers: [provideZonelessChangeDetection(), { provide: RetentionService, useValue: retention }],
    });
    return createNotice('task-1', lane, archiveState);
  }

  function createNotice(taskId: string, lane = '7-archive', archiveState: string | null = null) {
    const fixture = TestBed.createComponent(ArchivedTaskNoticeComponent);
    fixture.componentRef.setInput('lane', lane);
    fixture.componentRef.setInput('archiveState', archiveState);
    fixture.componentRef.setInput('taskId', taskId);
    fixture.detectChanges();
    return fixture;
  }

  it('ignores a late archive notice after switching to a different task', () => {
    const pending = new Subject<typeof manifest>();
    const retention = { getManifest: (id: string) => id === 'task-1' ? pending : of({ ...manifest, taskId: id, totalBytes: 4096 }) };
    const fixture = render(retention);
    fixture.componentRef.setInput('taskId', 'task-2');
    fixture.detectChanges();
    pending.next(manifest);
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('4.0 KiB in cold storage');
  });

  it('keeps the selected archive visible when a previous restore settles', async () => {
    const pending = new Subject<{ restored: boolean; taskId: string }>();
    const retention = { getManifest: (id: string) => of({ ...manifest, taskId: id }), restoreTask: () => pending };
    const fixture = render(retention);
    const restore = fixture.componentInstance.restore();
    fixture.componentRef.setInput('taskId', 'task-2');
    fixture.detectChanges();
    pending.next({ restored: true, taskId: 'task-1' });
    await restore;
    expect(fixture.componentInstance.manifest()?.taskId).toBe('task-2');
    expect(fixture.componentInstance.restoring()).toBe(false);
  });

  const archive = '/api/v1/management/retention/archive';

  function startRestore() {
    TestBed.configureTestingModule({
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = createNotice('task-1');
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(archive + '/task-1').flush(manifest);
    const restore = fixture.componentInstance.restore();
    const pendingRestore = http.expectOne(archive + '/task-1/restore');
    return { fixture, http, restore, pendingRestore };
  }

  it('discards a late cold manifest after returning to a task during its restore', async () => {
    const { fixture, http, restore, pendingRestore } = startRestore();
    fixture.componentRef.setInput('taskId', 'task-2');
    fixture.detectChanges();
    const other = http.expectOne(archive + '/task-2');
    fixture.componentRef.setInput('taskId', 'task-1');
    fixture.detectChanges();
    expect(other.cancelled).toBe(true);
    const pendingManifest = http.expectOne(archive + '/task-1');
    expect(pendingManifest.cancelled).toBe(false);

    pendingRestore.flush({ restored: true, taskId: 'task-1' });
    await restore;
    if (!pendingManifest.cancelled) pendingManifest.flush(manifest);
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="archived-task-notice"]')).toBeNull();
    http.verify();
  });

  it('cancels the returned task read in a new notice while the other task keeps loading', async () => {
    const { fixture, http, restore, pendingRestore } = startRestore();
    fixture.componentRef.setInput('taskId', 'task-2');
    fixture.detectChanges();
    const returning = createNotice('task-1');
    const read = http.expectOne(archive + '/task-1');
    pendingRestore.flush({ restored: true, taskId: 'task-1' });
    await restore;
    expect(read.cancelled).toBe(true);
    expect(returning.componentInstance.manifest()).toBeNull();
    http.expectOne(archive + '/task-2').flush({ ...manifest, taskId: 'task-2' });
    expect(fixture.componentInstance.manifest()?.taskId).toBe('task-2');
    http.verify();
  });

  it('shows the cold summary and restores with progress', async () => {
    const retention = { getManifest: () => of(manifest), restoreTask: () => of({ restored: true, taskId: 'task-1' }) };
    const fixture = render(retention, '6-completed', 'cold');
    expect(fixture.nativeElement.textContent).toContain('2.0 KiB in cold storage');
    expect(fixture.nativeElement.querySelector('[data-testid="archived-task-notice-state"]').dataset['tone']).toBe('info');
    fixture.nativeElement.querySelector('[data-testid="archived-task-restore"]').click();
    await fixture.whenStable(); fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="archived-task-notice"]')).toBeNull();
  }, 90_000);
});
