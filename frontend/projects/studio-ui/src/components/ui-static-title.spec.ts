import { ChangeDetectionStrategy, Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { DialogComponent } from './dialog/dialog.component';
import { EmptyStateComponent } from './empty-state/empty-state.component';
import { NotificationComponent } from './notification/notification.component';
import { PaneHeaderComponent } from './pane-header/pane-header.component';
import { SectionHeaderComponent } from './section-header/section-header.component';
import { SidesheetComponent } from './sidesheet/sidesheet.component';
import { StudioSidebarHeaderComponent } from './studio-sidebar-header/studio-sidebar-header.component';

@Component({
  imports: [
    DialogComponent,
    EmptyStateComponent,
    NotificationComponent,
    PaneHeaderComponent,
    SectionHeaderComponent,
    SidesheetComponent,
    StudioSidebarHeaderComponent,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './ui-static-title.spec.html',
})
class StaticTitleHost {}

describe('Static title inputs', () => {
  it('keeps the input and clears the native title on each host', () => {
    const fixture = TestBed.createComponent(StaticTitleHost);
    fixture.detectChanges();
    expect(fixture.debugElement.children).toHaveLength(7);
    for (const host of fixture.debugElement.children) {
      expect(host.componentInstance.title(), host.name).toBe('Delivery');
      expect(host.nativeElement.hasAttribute('title'), host.name).toBe(false);
      expect(host.nativeElement.textContent, host.name).toContain('Delivery');
    }
  });
});
