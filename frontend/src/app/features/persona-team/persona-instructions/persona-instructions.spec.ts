import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { PersonaInstructions } from '../../../services/instruction-catalog.service';
import { CATALOG } from '../../orchestrator/components/instruction-catalogue/testing/instruction-fixtures';
import { PersonaInstructionsComponent } from './persona-instructions';

async function mount(personaId: string) {
  await TestBed.configureTestingModule({
    imports: [PersonaInstructionsComponent],
    providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
  }).compileComponents();
  const fixture = TestBed.createComponent(PersonaInstructionsComponent);
  fixture.componentRef.setInput('personaId', personaId);
  fixture.detectChanges();
  return { fixture, http: TestBed.inject(HttpTestingController) };
}

async function settle(fixture: { detectChanges(): void }): Promise<void> {
  for (let i = 0; i < 4; i++) await Promise.resolve();
  fixture.detectChanges();
}

describe('PersonaInstructionsComponent', () => {
  it('lists the instructions the persona owns and the ones its runs read', async () => {
    const { fixture, http } = await mount('quality-lead');
    const [prompt, , , , , charter] = CATALOG.items;
    const response: PersonaInstructions = {
      personaId: 'quality-lead',
      title: 'Quality lead',
      owned: [prompt, charter],
      reads: [{ item: charter, reason: 'Charter, put into the persona\'s run prompt.' }],
      history: CATALOG.history,
    };
    http.expectOne('/api/admin/instructions/personas/quality-lead').flush(response);
    await settle(fixture);
    const host = fixture.nativeElement as HTMLElement;

    expect(host.querySelector('[data-testid="persona-instructions-owned"]')?.children.length).toBe(2);
    expect(host.querySelector('[data-testid="persona-instruction-owned-prompt:code-review-step.md"]')?.textContent)
      .toContain('in v0.9.5');
    expect(host.querySelector('[data-testid="persona-instruction-read-charter:quality-lead"]')?.textContent)
      .toContain('Charter, put into the persona\'s run prompt.');
    http.verify();
  });

  it('explains why a custom Agent role has no shipped instructions', async () => {
    const { fixture, http } = await mount('custom-fork');
    http.expectOne('/api/admin/instructions/personas/custom-fork')
      .flush({ error: 'Unknown persona' }, { status: 404, statusText: 'Not Found' });
    await settle(fixture);

    expect((fixture.nativeElement as HTMLElement).textContent).toContain('This custom Agent role has no shipped instructions.');
    http.verify();
  });
});
