import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { QuickChangeUpdates } from '../../../core/quick-change-updates';
import { QuickWishComponent } from './quick-wish';

const address = '/api/projects/Website/deploy/quick-wishes';
const endpoint = '/api/projects/Website/deploy/quick-changes';

describe('QuickWishComponent', () => {
  const revision = signal(0);
  let http: HttpTestingController;
  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [QuickWishComponent],
      providers: [provideHttpClient(), provideHttpClientTesting(),
        { provide: QuickChangeUpdates, useValue: { connected: signal(true), revision } }],
    });
    http = TestBed.inject(HttpTestingController);
  });
  afterEach(() => http.verify());

  function open(targets: string[], note: string | null = null, quickChanges = 'beta-and-master') {
    const fixture = TestBed.createComponent(QuickWishComponent);
    fixture.componentRef.setInput('project', 'Website');
    fixture.detectChanges();
    http.expectOne(address).flush({
      project: 'Website', quickChanges, targets: targets.map(target => ({ target, note })), cards: [], changes: [], quickChangesNote: note,
    });
    fixture.detectChanges();
    return fixture;
  }

  it.each(['no right', 'off'])('hides the wish with %s', reason => {
    const fixture = reason === 'off' ? open(['beta'], null, 'off') : open([]);
    expect(fixture.nativeElement.querySelector('form')).toBeNull();
    expect(fixture.nativeElement.querySelector('textarea')).toBeNull();
  });

  it('submits the chosen target and shows the returned error without losing the text', () => {
    const fixture = open(['beta', 'master']);
    const control = fixture.nativeElement.querySelector('select') as HTMLSelectElement;
    control.value = 'master';
    control.dispatchEvent(new Event('change'));
    fixture.componentInstance.text.set('Update the title');
    fixture.detectChanges();
    (fixture.nativeElement.querySelector('button') as HTMLButtonElement).click();
    const sent = http.expectOne(endpoint);
    expect(sent.request.body.target).toBe('master');
    sent.flush({ message: 'Deployment is on hold.' }, { status: 409, statusText: 'Conflict' });
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('Deployment is on hold.');
    expect(fixture.nativeElement.querySelector('textarea').value).toBe('Update the title');
  });

  it('keeps the only target and retries with the same ID after a lost response', () => {
    const fixture = open(['master']);
    const component = fixture.componentInstance;
    expect(fixture.nativeElement.textContent).toContain('Master');
    expect(fixture.nativeElement.querySelector('select')).toBeNull();
    component.text.set('Move the title');
    component.send();
    component.send();
    const first = http.expectOne(endpoint);
    expect(first.request.body.target).toBe('master');
    first.error(new ProgressEvent('offline'));
    component.send();
    const second = http.expectOne(endpoint);
    expect(second.request.body).toEqual(first.request.body);
    second.flush({ key: 'WEB-1', state: '2-ready', quick: { target: 'master', at: new Date().toISOString() } });
    http.expectOne(address).flush({ targets: [], changes: [], cards: [] });
  });

  it('offers the two permitted targets and rereads the snapshot on a live update', () => {
    const fixture = open(['beta', 'master']);
    expect(Array.from(fixture.nativeElement.querySelectorAll('option'), (node: HTMLOptionElement) => node.value)).toEqual(['beta', 'master']);
    revision.update(value => value + 1);
    fixture.detectChanges();
    http.expectOne(address).flush({ project: 'Website', targets: [], changes: [], cards: [] });
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('form')).toBeNull();
  });

  it('replaces the control with the deploy note', () => {
    const fixture = open(['beta'], 'The Beta needs an approval.');
    expect(fixture.nativeElement.textContent).toContain('The Beta needs an approval.');
    expect(fixture.nativeElement.querySelector('button')).toBeNull();
  });
});
