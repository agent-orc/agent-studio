import { ChangeDetectionStrategy, Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { WORKSPACE_DIRECTORY_PROVIDER } from './services/workspace-directory.provider';
import { WikiMetaPanelStateService } from './features/project-detail/components/project-wiki-section/wiki-meta-panel-state.service';
import { DetailLayoutComponent } from './components/detail-layout/detail-layout.component';
import { PageSectionComponent } from './components/page-section/page-section.component';
import { SecretRevealComponent } from './components/secret-reveal/secret-reveal.component';
import { WorkspaceViewComponent } from './components/workspace-view/workspace-view.component';
import { TaskColumnComponent } from './features/board/components/task-column/task-column';
import { InstallationOverviewComponent } from './features/deployments/components/installation-overview/installation-overview';
import { DossierDecisionCommentsComponent } from './features/dossier-reader/components/dossier-decision-comments/dossier-decision-comments';
import { DossierDecisionProgressComponent } from './features/dossier-reader/components/dossier-decision-progress/dossier-decision-progress';
import { MobilePageComponent } from './features/mobile/kit/mobile-page/mobile-page';
import { DecideCardLinkComponent } from './features/mobile/pages/decide/decide-card-link/decide-card-link';
import { TeamDecisionListComponent } from './features/operator-attention/decision-desk/team-decision-list/team-decision-list';
import { WikiMetaSectionComponent } from './features/project-detail/components/project-wiki-section/wiki-meta-section/wiki-meta-section.component';
import { WikiPageActionsComponent } from './features/project-detail/components/project-wiki-section/wiki-page-actions/wiki-page-actions';
import { DocumentDetailsMenuComponent } from './features/task-detail/components/prompt-pane/files-pane/document-details-menu/document-details-menu.component';
import { TaskPromptPopoverComponent } from './features/task-detail/components/prompt-pane/task-prompt-popover/task-prompt-popover.component';

@Component({
  imports: [
    DetailLayoutComponent,
    PageSectionComponent,
    SecretRevealComponent,
    WorkspaceViewComponent,
    TaskColumnComponent,
    InstallationOverviewComponent,
    DossierDecisionCommentsComponent,
    DossierDecisionProgressComponent,
    MobilePageComponent,
    DecideCardLinkComponent,
    TeamDecisionListComponent,
    WikiMetaSectionComponent,
    WikiPageActionsComponent,
    DocumentDetailsMenuComponent,
    TaskPromptPopoverComponent,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './static-title.spec.html',
})
class StaticTitleHost {
  readonly read = { state: signal('loaded' as const), loadedAt: signal(1), retry: () => undefined };
}

describe('Static title inputs', () => {
  it('keeps the input and clears the native title on each host', () => {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(), provideHttpClientTesting(), provideRouter([]),
        WORKSPACE_DIRECTORY_PROVIDER, WikiMetaPanelStateService,
      ],
    });
    const fixture = TestBed.createComponent(StaticTitleHost);
    fixture.detectChanges();
    expect(fixture.debugElement.children).toHaveLength(15);
    const nameOnly = [
      'app-mobile-decide-card-link', 'app-dossier-decision-progress', 'app-dossier-decision-comments',
      'app-document-details-menu', 'app-task-prompt-popover',
    ];
    for (const host of fixture.debugElement.children) {
      expect(host.componentInstance.title(), host.name).toBe('Delivery');
      expect(host.nativeElement.hasAttribute('title'), host.name).toBe(false);
      if (nameOnly.includes(host.name)) {
        expect(host.nativeElement.querySelector('[aria-label*="Delivery"]'), host.name).toBeTruthy();
      } else if (host.name !== 'app-wiki-page-actions') {
        expect(host.nativeElement.textContent, host.name).toContain('Delivery');
      }
    }
  });
});
