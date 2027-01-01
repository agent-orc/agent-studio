import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { beforeEach, describe, expect, it } from 'vitest';
import { LookService } from './look.service';

const member = { id: 'one', name: 'Casey', roleId: 'former-role', role: 'Former role' };

describe('LookService', () => {
  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting(), LookService] });
  });

  function load(id: string) {
    const look = TestBed.inject(LookService);
    const root = '/api/projects/' + id + '/team';
    const done = look.load({ id, name: id, workspaceId: 'workspace', root });
    const request = TestBed.inject(HttpTestingController).expectOne(root + '/load');
    return { look, request, done };
  }

  it('keeps the last picture choice when the People drawings arrive late', async () => {
    const { look, request, done } = load('first');
    request.flush({ definition: { members: ['one'] }, members: [member], roles: [] });
    await done;
    const pending = look.chooseSet('people');
    await look.chooseSet('birds');
    await pending;
    expect(look.draft()?.set).toBe('birds');
    expect(look.draft()?.members['one'].pictures['birds']).toMatchObject({ set: 'birds' });
  });

  it('keeps an empty team open when the previous project answers late', async () => {
    const first = load('first');
    const { look, request, done } = load('second');
    request.flush({ definition: { members: [], presentationStyle: { set: 'flowers' } }, members: [], roles: [] });
    await done;
    first.request.flush({ definition: { members: ['one'] }, members: [member] });
    await first.done;
    expect(look.status()).toBe('ready');
    expect(look.members()).toEqual([]);
    expect(look.alike()).toEqual([]);
    expect(look.unsaved()).toBe(false);
  });

  it('keeps the member and stored voice after the role leaves the catalogue', async () => {
    const { look, request, done } = load('first');
    request.flush({
      definition: { members: ['one'], memberSettings: { one: { presentation: { speech: { voice: 'Kore' } } } } },
      members: [member], roles: [],
    });
    await done;
    expect(look.members()).toEqual([{ ...member, place: 0 }]);
    expect(look.draft()?.members['one'].speech.voice).toBe('Kore');
  });
});
