import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { studioOpSetupLine, type CreatedApiToken } from '../../models/api-token.model';
import { AccessSelectionService } from '../../services/access-selection.service';
import { AccessService } from '../../services/access.service';
import { fakeAccessService } from '../../testing/access-fixtures';
import { AccessApiTokenFormComponent } from './access-api-token-form.component';

/** Built at runtime so no token-shaped literal lands in source. */
const SECRET = ['api', 'tok_ops', Math.random().toString(36).slice(2)].join('.');

describe('AccessApiTokenFormComponent', () => {
  let access: ReturnType<typeof fakeAccessService> & { createApiToken: ReturnType<typeof vi.fn> };
  let selection: AccessSelectionService;
  let fixture: ComponentFixture<AccessApiTokenFormComponent>;
  let element: HTMLElement;

  beforeEach(async () => {
    const created: CreatedApiToken = {
      token: { id: 'tok_ops', name: 'studio-op on build host', role: 'operator', projects: ['*'], createdBy: 'usr_owner',
        createdAt: '2026-12-07T09:00:00Z', expiresAt: '2027-01-06T09:00:00Z', lastUsedAt: null, revokedAt: null },
      secret: SECRET,
    };
    access = { ...fakeAccessService(), createApiToken: vi.fn(() => Promise.resolve(created)) };
    await TestBed.configureTestingModule({
      imports: [AccessApiTokenFormComponent],
      providers: [provideZonelessChangeDetection(), AccessSelectionService, { provide: AccessService, useValue: access }],
    }).compileComponents();
    selection = TestBed.inject(AccessSelectionService);
    selection.create('api-token');
    fixture = TestBed.createComponent(AccessApiTokenFormComponent);
    fixture.detectChanges();
    element = fixture.nativeElement as HTMLElement;
  });

  const byTestId = <T extends HTMLElement = HTMLElement>(id: string) => element.querySelector(`[data-testid="${id}"]`) as T | null;

  function type(id: string, value: string): void {
    const input = byTestId<HTMLInputElement>(id)!;
    input.value = value;
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
  }

  it('explains in one line what each role can do', () => {
    expect(byTestId('access-api-token-role-help-operator')?.textContent).toContain('Runs the board through studio-op');
    expect(byTestId('access-api-token-role-help-operator')?.textContent).toContain('confirmation levels decide what waits for you');
    expect(byTestId('access-api-token-role-help-viewer')?.textContent).toBe('Reads boards, cards, runs and logs. It cannot change anything.');
    expect(byTestId<HTMLInputElement>('access-api-token-role-operator')!.checked).toBe(true);
  });

  it('says why Create waits until a name and a project are chosen', () => {
    const create = byTestId<HTMLButtonElement>('access-api-token-create')!;
    expect(create.disabled).toBe(true);
    expect(byTestId('access-api-token-missing')?.textContent).toBe('Name the token after the tool or host that uses it.');

    type('access-api-token-name', 'studio-op on build host');
    byTestId<HTMLInputElement>('access-api-token-all-projects')!.click();
    fixture.detectChanges();
    expect(create.disabled).toBe(true);
    expect(byTestId('access-api-token-missing')?.textContent).toBe('Choose at least one project, or all projects.');

    byTestId<HTMLInputElement>('access-api-token-project-PROJ-001')!.click();
    fixture.detectChanges();
    expect(create.disabled).toBe(false);
    expect(byTestId('access-api-token-missing')).toBeNull();
  });

  it('creates the token and shows the secret once with a setup line that never holds the token', async () => {
    type('access-api-token-name', '  studio-op on build host ');
    byTestId<HTMLInputElement>('access-api-token-role-viewer')!.click();
    byTestId<HTMLInputElement>('access-api-token-role-operator')!.click();
    const lifetime = byTestId<HTMLSelectElement>('access-api-token-lifetime')!;
    lifetime.value = '90';
    lifetime.dispatchEvent(new Event('change'));
    const before = Date.now();
    byTestId<HTMLButtonElement>('access-api-token-create')!.click();
    await fixture.whenStable();
    fixture.detectChanges();

    expect(access.createApiToken).toHaveBeenCalledOnce();
    const [name, role, projects, expiresAt] = access.createApiToken.mock.calls[0] as [string, string, string[], string];
    expect([name, role, projects]).toEqual(['studio-op on build host', 'operator', ['*']]);
    const days = (Date.parse(expiresAt) - before) / 86_400_000;
    expect(days).toBeGreaterThan(89.9);
    expect(days).toBeLessThan(90.1);

    expect(byTestId('access-api-token-issued-value')?.textContent).toBe(SECRET);
    const line = byTestId('access-api-token-setup-line')!.textContent!;
    expect(line).toBe(studioOpSetupLine(window.location.origin));
    expect(line).toContain('~/.config/agent-studio/studio-op.json');
    expect(line).toContain('cat > ~/.config/agent-studio/operator-token');
    expect(line).toContain(`"url":"${window.location.origin}"`);
    expect(line).not.toContain(SECRET);
    expect(byTestId('access-api-token-setup')?.textContent).toContain('studio-op auth status');

    byTestId<HTMLButtonElement>('access-api-token-issued-done')!.click();
    fixture.detectChanges();
    expect(selection.selection()).toBeNull();
  });

  it('writes the config with the origin and reads the token from standard input', () => {
    expect(studioOpSetupLine('https://studio.example.test/')).toBe(
      'umask 077 && mkdir -p ~/.config/agent-studio && printf \'%s\\n\' \'{"url":"https://studio.example.test","tokenFile":"operator-token"}\' '
      + '> ~/.config/agent-studio/studio-op.json && cat > ~/.config/agent-studio/operator-token');
  });
});
