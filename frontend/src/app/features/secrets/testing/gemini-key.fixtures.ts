import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection, type Type } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { AuthSessionState, type AuthStatus } from '../../../services/auth.service';
import { GEMINI_KEY_NAME } from '../../../models/gemini-key.model';

export function record(status: 'active' | 'revoked' = 'active', lastUsedAt: string | null = null) {
  const version = (n: number, createdAt: string, createdBy: string, active: boolean) =>
    ({ version: n, origin: 'put', active, createdAt, createdBy, revokedAt: null, revokedBy: null, lastUsedAt: null });
  return {
    reference: `secret://workspace/${GEMINI_KEY_NAME}`, scope: 'workspace', scopeKind: 'workspace', name: GEMINI_KEY_NAME, status,
    currentVersion: status === 'active' ? 2 : null, createdAt: '2026-10-01T12:00:00Z', createdBy: 'human:first.owner',
    updatedAt: '2026-12-28T12:00:00Z', updatedBy: 'human:second.owner', rotatedAt: null, rotatedBy: null,
    lastUsedAt, lastUsedBy: null, lastUsedPurpose: null,
    versions: [version(2, '2026-12-27T12:00:00Z', 'human:second.owner', status === 'active'), version(1, '2026-10-01T12:00:00Z', 'human:first.owner', false)],
  };
}

export function overview(secrets: readonly object[], unreadable: readonly object[] = []) {
  return { store: 'builtin', keySource: 'key-file', canWriteWorkspace: true, secrets, unreadable, backends: [], backendHealth: [] };
}

/** Renders one component for a signed-in person; the server is mocked. */
export function setup(component: Type<unknown>, role: 'owner' | 'operator') {
  TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
  TestBed.inject(AuthSessionState).status.set({ profile: 'networked', bootstrapRequired: false, authenticated: true,
    user: { id: 'u', username: 'u', displayName: 'U', role, projects: ['*'], disabled: false, mustChangePassword: false } } satisfies AuthStatus);
  const http = TestBed.inject(HttpTestingController);
  const fixture = TestBed.createComponent(component);
  fixture.detectChanges();
  const root = fixture.nativeElement as HTMLElement;
  const find = <T extends HTMLElement>(id: string) => root.querySelector<T>(`[data-testid="${id}"]`);
  return {
    http, root, find,
    answer: (body: object) => { http.expectOne('/api/secrets').flush(body); fixture.detectChanges(); },
    click: (id: string) => { find(id)!.click(); fixture.detectChanges(); },
    type: (value: string) => {
      const field = find<HTMLInputElement>('gemini-key-value')!;
      field.value = value;
      field.dispatchEvent(new Event('input'));
      fixture.detectChanges();
    },
    detect: () => fixture.detectChanges(),
  };
}
