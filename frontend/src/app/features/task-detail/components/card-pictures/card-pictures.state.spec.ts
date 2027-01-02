import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import type { TaskInfo } from '../../../../models/task.model';
import { CardPictures } from './card-pictures.state';
import { picture, scene } from './card-pictures.fixtures';

describe('CardPictures', () => {
  const card = (key: string) => ({ id: key, key, projectName: 'demo', state: '5-human-review' }) as TaskInfo;
  const info = signal(card('AGT-1'));
  const phone = signal(false);
  let pictures: CardPictures;

  function create(hash: string): void {
    location.hash = hash;
    pictures = TestBed.runInInjectionContext(() => new CardPictures(info, phone, signal(false)));
    TestBed.tick();
  }
  const answer = (key = 'AGT-1') => TestBed.inject(HttpTestingController).expectOne(`/api/tasks/${key}/pictures?project=demo`);
  const scenes = [scene('board', picture('board/after-1440-light'), picture('board/after-390-light'), picture('board/before-1440-light')),
    scene('head', picture('head/after-1440-dark'), picture('head/1440-dark', { attempt: 0 }))];

  beforeEach(() => {
    info.set(card('AGT-1'));
    phone.set(false);
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
  });
  afterEach(() => { location.hash = ''; });

  it('opens the scene of the address and writes the next one into it', () => {
    create('#/tasks/AGT-1/pictures/head&filters=x');
    answer().flush({ scenes });
    expect(pictures.scene()!.id).toBe('head');
    pictures.step(-1);
    pictures.writeAddress(pictures.scene()!.id);
    expect(location.hash).toBe('#/tasks/AGT-1/pictures/board&filters=x');
    pictures.step(-1);
    expect(pictures.index()).toBe(0);
  });

  it('follows an address that changes, and leaves the address of another page alone', () => {
    create('#/tasks/AGT-1/pictures');
    answer().flush({ scenes });
    expect(pictures.scene()!.id).toBe('board');
    history.replaceState(null, '', '#/tasks/AGT-1/pictures/head');
    window.dispatchEvent(new PopStateEvent('popstate'));
    expect(pictures.scene()!.id).toBe('head');
    history.replaceState(null, '', '#/projects/PROJ-1');
    pictures.writeAddress('board');
    expect(location.hash).toBe('#/projects/PROJ-1');
  });

  it('begins with the first scene for an unknown one, and again for another card', () => {
    create('#/tasks/AGT-1/pictures/gone');
    answer().flush({ scenes });
    expect(pictures.scene()!.id).toBe('board');
    pictures.show('head');
    pictures.choose('stage', 'after');
    info.set(card('AGT-2'));
    TestBed.tick();
    answer('AGT-2').flush({ scenes });
    expect(pictures.scene()!.id).toBe('board');
    expect(pictures.shown()!.url).toBe('/board/after-1440-light');
  });

  it('keeps the chosen variant for the next scene, and one chosen attempt for its scene only', () => {
    create('');
    answer().flush({ scenes });
    pictures.choose('stage', 'before');
    expect(pictures.shown()!.url).toBe('/board/before-1440-light');
    pictures.step(1);
    expect(pictures.shown()!.url).toBe('/head/after-1440-dark');
    pictures.chooseVersion('results/head/1440-dark');
    expect(pictures.shown()!.attempt).toBe(0);
    pictures.step(-1);
    expect(pictures.shown()!.url).toBe('/board/before-1440-light');
  });

  it('begins with the phone picture on a phone', () => {
    phone.set(true);
    create('');
    answer().flush({ scenes });
    expect(pictures.shown()!.url).toBe('/board/after-390-light');
  });

  it('asks again after an error and takes an answer without scenes as none', () => {
    create('');
    answer().flush('no', { status: 500, statusText: 'no' });
    expect(pictures.loadState()).toBe('error');
    pictures.refresh();
    TestBed.tick();
    answer().flush([]);
    expect(pictures.loadState()).toBe('ready');
    expect(pictures.scenes()).toEqual([]);
  });
});
