import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { WorkspaceOrchestratorDefaultsComponent } from './workspace-orchestrator-defaults.component';

describe('WorkspaceOrchestratorDefaultsComponent', () => {
  it('writes and resets the defaults of the selected workspace', () => {
    TestBed.configureTestingModule({
      imports: [WorkspaceOrchestratorDefaultsComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(WorkspaceOrchestratorDefaultsComponent);
    fixture.componentRef.setInput('workspaces', [
      { id: 'ws-one', displayName: 'One', isDefault: true, projects: [] },
      { id: 'ws-two', displayName: 'Two', isDefault: false, projects: [] },
    ]);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/cli/claude/models').flush({ models: [{ id: 'model-a', label: 'Model A' }], source: 'test' });
    const defaults = {
      orchestratorModel: null, orchestratorThinkingLevel: null, autonomyLevel: null,
      defaultOrchestratorModel: 'model-a', defaultAutonomyLevel: 2, autoApplyModelMigrations: true,
    };
    http.expectOne('/api/workspaces/ws-one/settings').flush(defaults);
    fixture.detectChanges();
    const host: HTMLElement = fixture.nativeElement;
    const select = host.querySelector('select')!;
    select.value = 'ws-two';
    select.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    http.expectOne('/api/workspaces/ws-two/settings').flush(defaults);
    fixture.detectChanges();

    const model = host.querySelector<HTMLSelectElement>('[data-testid="workspace-orchestrator-model"]')!;
    model.value = 'model-a';
    model.dispatchEvent(new Event('change'));
    const write = http.expectOne('/api/workspaces/ws-two/orchestrator-model');
    expect(write.request.body.model).toBe('model-a');
    write.flush({ orchestratorModel: 'model-a', orchestratorThinkingLevel: null });
    fixture.detectChanges();

    const autonomy = host.querySelector<HTMLSelectElement>('[data-testid="workspace-orchestrator-autonomy"]')!;
    autonomy.value = '4';
    autonomy.dispatchEvent(new Event('change'));
    const autonomyWrite = http.expectOne('/api/workspaces/ws-two/autonomy');
    expect(autonomyWrite.request.body).toEqual({ level: 4 });
    autonomyWrite.flush({ autonomyLevel: 4 });
    fixture.detectChanges();
    autonomy.value = '-1';
    autonomy.dispatchEvent(new Event('change'));
    const reset = http.expectOne('/api/workspaces/ws-two/autonomy');
    expect(reset.request.body).toEqual({ level: null });
    reset.flush({ autonomyLevel: null });
    fixture.detectChanges();
    expect(host.textContent).toContain('Workspace default saved.');
    http.verify();
  });
});
