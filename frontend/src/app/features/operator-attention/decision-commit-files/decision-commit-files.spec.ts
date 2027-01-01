import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import type { DecisionCommit } from '../decision-desk/decision-detail';
import { DecisionCommitFilesComponent } from './decision-commit-files';

describe('DecisionCommitFilesComponent', () => {
  const href = '/api/tasks/REL-12/commits/abc/files?project=release-control';
  const names = (count: number) => Array.from({ length: count }, (_, index) => `src/file-${index}.ts`);

  function render(shown: number, fileCount: number) {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(DecisionCommitFilesComponent);
    fixture.componentRef.setInput('item', {
      commit: { sha: 'abc', files: names(shown) }, files: { label: 'Commit files', href }, fileCount,
    } as unknown as DecisionCommit);
    fixture.detectChanges();
    const host: HTMLElement = fixture.nativeElement;
    const button = (text: string) => Array.from(host.querySelectorAll('button')).find(entry => entry.textContent?.includes(text));
    return { fixture, host, button, http: TestBed.inject(HttpTestingController) };
  }

  it('shows 50 of the files and loads the rest from the commit file route on demand', () => {
    const { fixture, host, button, http } = render(50, 1204);
    button('50 of 1,204 files')!.click();
    fixture.detectChanges();
    expect(host.querySelectorAll('li')).toHaveLength(50);
    http.expectNone(href);

    button('Show all 1,204 files')!.click();
    fixture.detectChanges();
    expect(button('Show all')!.disabled).toBe(true);
    expect(button('Show all')!.getAttribute('aria-busy')).toBe('true');
    http.expectOne(href).flush({ sha: 'abc', files: names(1204).map(path => ({ path, status: 'A' })) });
    fixture.detectChanges();
    expect(host.querySelectorAll('li')).toHaveLength(1204);
    expect(button('Show all')).toBeUndefined();
    expect(host.textContent).toContain('All 1,204 files shown');
    http.verify();
  });

  it('keeps the first names and offers a retry when the route fails or has no list', () => {
    const { fixture, host, button, http } = render(50, 1204);
    button('50 of 1,204 files')!.click();
    fixture.detectChanges();
    button('Show all')!.click();
    http.expectOne(href).flush('', { status: 500, statusText: 'Server error' });
    fixture.detectChanges();
    expect(host.querySelector('[role="alert"]')).not.toBeNull();
    expect(host.querySelectorAll('li')).toHaveLength(50);

    button('Show all')!.click();
    http.expectOne(href).flush({ sha: 'abc', files: [] });
    fixture.detectChanges();
    expect(host.querySelector('[role="alert"]')).not.toBeNull();
    expect(button('50 of 1,204 files')).toBeDefined();
  });

  it('shows a complete list without a load button', () => {
    const { fixture, button } = render(3, 3);
    button('3 files')!.click();
    fixture.detectChanges();
    expect(button('Show all')).toBeUndefined();
  });
});
