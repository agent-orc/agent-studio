import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { StudioTabStateService } from '../../../../core/navigation/studio-tab-state.service';
import type { TaskInfo } from '../../../../models/task.model';
import { ShellAccessService } from '../../../../services/shell-access.service';
import { TaskReferenceNavigationService } from '../../../../services/task-reference-navigation.service';
import { PendingReleaseNavigationService } from '../../../../services/pending-release-navigation.service';
import { ReleaseWaitLinkComponent } from './release-wait-link';

describe('ReleaseWaitLinkComponent', () => {
  function render(task: Partial<TaskInfo>, operator = true) {
    const tabs = { open: vi.fn() };
    const references = { openReferenceOrNotify: vi.fn() };
    TestBed.configureTestingModule({ providers: [
      { provide: StudioTabStateService, useValue: tabs },
      { provide: TaskReferenceNavigationService, useValue: references },
      { provide: ShellAccessService, useValue: { operator: signal(operator) } },
    ] });
    const fixture = TestBed.createComponent(ReleaseWaitLinkComponent);
    fixture.componentRef.setInput('task', task);
    fixture.detectChanges();
    const host: HTMLElement = fixture.nativeElement;
    return { host, tabs, references, link: host.querySelector<HTMLButtonElement>('[data-testid="release-wait-link"]'),
      navigation: TestBed.inject(PendingReleaseNavigationService) };
  }
  const waiting = { state: '2-ready', waitsOn: { blocked: true, cycleDetected: false, items: [], releaseTargetKeys: ['LIB-1'] } } as Partial<TaskInfo>;

  it('names the finished card and opens its item in Needs you without opening the waiting card', () => {
    const { host, link, tabs, navigation } = render(waiting);
    const opened = vi.fn();
    host.addEventListener('click', opened);
    expect(host.textContent).toContain('Show release of LIB-1');
    link!.click();
    expect(tabs.open).toHaveBeenCalledExactlyOnceWith({ kind: 'decision-desk', view: 'needs' });
    expect(navigation.requested()).toBe('LIB-1');
    expect(opened).not.toHaveBeenCalled();
  });

  it('opens the finished card in a session without Needs you', () => {
    const { link, tabs, references } = render(waiting, false);
    link!.click();
    expect(tabs.open).not.toHaveBeenCalled();
    expect(references.openReferenceOrNotify).toHaveBeenCalledExactlyOnceWith('LIB-1');
  });

  it('opens the finished card when the desk has no such item, and only once', () => {
    const { link, references, navigation } = render(waiting);
    link!.click();
    navigation.answer(false);
    navigation.answer(false);
    expect(references.openReferenceOrNotify).toHaveBeenCalledExactlyOnceWith('LIB-1');
    expect(navigation.requested()).toBeNull();
  });

  it('stays silent outside Ready and without a missing release', () => {
    expect(render({ ...waiting, state: '3-progress' }).link).toBeNull();
    TestBed.resetTestingModule();
    expect(render({ state: '2-ready', waitsOn: { blocked: true, cycleDetected: false, items: [] } } as Partial<TaskInfo>).link).toBeNull();
  });
});
