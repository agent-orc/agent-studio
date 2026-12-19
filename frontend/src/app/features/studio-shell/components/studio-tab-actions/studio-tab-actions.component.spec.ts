import { afterEach, describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { StudioTabActionsComponent } from './studio-tab-actions.component';

/**
 * AGT-2819 split the studio view bar's action strip out of `app.html`. These
 * cases pin the strip's public behaviour - which cluster renders for which tab,
 * what each control emits, and what it refuses while mutations are blocked.
 * The open task's cluster moved to the task header in AGT-5021
 * (`task-header.component.spec.ts`).
 */
interface Overrides {
  documentHistoryVisible?: boolean;
  canNavigateBack?: boolean;
  canNavigateForward?: boolean;
  documentHistoryLength?: number;
  boardActionsVisible?: boolean;
  groupByDossier?: boolean;
  mutationsBlocked?: boolean;
}

async function build(overrides: Overrides = {}) {
  TestBed.resetTestingModule();
  await TestBed.configureTestingModule({
    imports: [StudioTabActionsComponent],
    providers: [
      provideZonelessChangeDetection(),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideRouter([]),
    ],
  }).compileComponents();
  const fixture = TestBed.createComponent(StudioTabActionsComponent);
  const inputs: Required<Overrides> = {
    documentHistoryVisible: false,
    canNavigateBack: false,
    canNavigateForward: false,
    documentHistoryLength: 0,
    boardActionsVisible: false,
    groupByDossier: false,
    mutationsBlocked: false,
    ...overrides,
  };
  for (const [name, value] of Object.entries(inputs)) {
    fixture.componentRef.setInput(name, value);
  }
  fixture.detectChanges();
  return fixture;
}

function query(fixture: Awaited<ReturnType<typeof build>>, testId: string): HTMLElement | null {
  return fixture.nativeElement.querySelector(`[data-testid="${testId}"]`);
}

afterEach(() => {
  TestBed.resetTestingModule();
});

describe('StudioTabActionsComponent - document history', () => {
  it('renders nothing for a tab without document history', async () => {
    const fixture = await build();
    expect(query(fixture, 'studio-document-history')).toBeNull();
  });

  it('disables the arrows the history cannot travel', async () => {
    const fixture = await build({
      documentHistoryVisible: true,
      canNavigateBack: true,
      documentHistoryLength: 3,
    });
    expect((query(fixture, 'studio-document-back') as HTMLButtonElement).disabled).toBe(false);
    expect((query(fixture, 'studio-document-forward') as HTMLButtonElement).disabled).toBe(true);
    expect(query(fixture, 'studio-document-history')?.getAttribute('data-history-length')).toBe('3');
  });

  it('emits the travel direction the user pressed', async () => {
    const fixture = await build({ documentHistoryVisible: true, canNavigateBack: true });
    const seen: (1 | -1)[] = [];
    fixture.componentInstance.navigateDocumentHistory.subscribe(delta => seen.push(delta));
    query(fixture, 'studio-document-back')!.click();
    expect(seen).toEqual([-1]);
  });
});

describe('StudioTabActionsComponent - board actions', () => {
  it('labels the grouping toggle by the view it switches to', async () => {
    const lanes = await build({ boardActionsVisible: true, groupByDossier: false });
    expect(query(lanes, 'studio-board-dossier-toggle')?.textContent).toContain('Lanes');
    const dossiers = await build({ boardActionsVisible: true, groupByDossier: true });
    expect(query(dossiers, 'studio-board-dossier-toggle')?.textContent).toContain('Documents');
    expect(query(dossiers, 'studio-board-dossier-toggle')?.getAttribute('aria-pressed')).toBe('true');
  });
  it('blocks Add task while mutations are blocked', async () => {
    const fixture = await build({ boardActionsVisible: true, mutationsBlocked: true });
    expect((query(fixture, 'studio-board-add-task') as HTMLButtonElement).disabled).toBe(true);
  });

  it('emits the add-task request', async () => {
    const fixture = await build({ boardActionsVisible: true });
    let requested = 0;
    fixture.componentInstance.addTask.subscribe(() => (requested += 1));
    query(fixture, 'studio-board-add-task')!.click();
    expect(requested).toBe(1);
  });
});
