import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { signal } from '@angular/core';
import { AuthSessionState } from '../../../../../services/auth.service';
import { ReviewerSession } from '../../../../../services/reviewer-session.service';
import { address, type Latest } from '../quality-data';
import { file } from './fixture';
import { CityComponent } from './city';

describe('City', () => {
  const status = signal({ profile: 'local' });
  const reader = signal(false);
  const source = file({ path: 'Test.cs', repairs: 2, coverage: undefined });
  beforeEach(async () => {
    status.set({ profile: 'local' });
    reader.set(false);
    await TestBed.configureTestingModule({
      imports: [CityComponent],
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: AuthSessionState, useValue: { status } },
        { provide: ReviewerSession, useValue: { reviewsOnly: () => reader() } },
      ],
    }).compileComponents();
  });
  function setup() {
    const component = TestBed.createComponent(CityComponent);
    const ref = component.componentRef;
    ref.setInput('data', { commit: 'a', baseCommit: 'b' } as Latest);
    ref.setInput('files', [source]);
    ref.setInput('items', []);
    ref.setInput('project', 'North Wind');
    ref.setInput('route', { ...address(), question: 'breaking' });
    component.detectChanges();
    return component;
  }
  it('offers only a draft and withholds it in read-only sessions', () => {
    const component = setup();
    const host: HTMLElement = component.nativeElement;
    const button = () => host.querySelector<HTMLButtonElement>('aside .btn--primary');
    const drafts: string[] = [];
    component.componentInstance.followUp.subscribe((d) => drafts.push(d.prefill));
    expect(drafts).toEqual([]);
    button()!.click();
    expect(drafts[0]).toContain(source.path);
    reader.set(true);
    component.detectChanges();
    expect(button()).toBeNull();
    component.componentInstance.create();
    reader.set(false);
    status.set({ profile: 'public-demo-readonly' });
    component.detectChanges();
    expect(button()).toBeNull();
    expect(drafts).toHaveLength(1);
  });
  it('keeps stale coverage separate from a fresh commit', async () => {
    const component = setup();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/North%20Wind/code-quality/coverage').flush({
      coverageCommit: 'before',
      files: [{ path: source.path, counts: { lines: { covered: 1, total: 10 } } }],
    });
    await component.whenStable();
    expect(component.componentInstance.hasCoverage()).toBe(false);
  });
});
