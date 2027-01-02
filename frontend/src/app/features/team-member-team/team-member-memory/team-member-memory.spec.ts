import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { TeamMemberMemoryComponent } from './team-member-memory';

describe('TeamMemberMemoryComponent', () => {
  it('does not show a stale note result on a different member navigated to mid-request (AGT-5751)', async () => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(TeamMemberMemoryComponent);
    const http = TestBed.inject(HttpTestingController);
    fixture.componentRef.setInput('endpoint', '/api/workspaces/ws/team-members/instances/one');
    fixture.componentRef.setInput('section', 'notes');
    fixture.detectChanges();
    const view = fixture.componentInstance;

    const row = { note: { id: 'n1', kind: 'lesson', source: 'x', created: '2027-01-01T00:00:00Z', expires: null, areas: [], text: 'hi' },
      revision: 'r1', useCount: 0, lastUsedAtUtc: null };
    http.expectOne('/api/workspaces/ws/team-members/instances/one/notes').flush([row]);

    const deletion = view.change(row, 'delete');
    const request = http.expectOne(req => req.method === 'DELETE' && req.url === '/api/workspaces/ws/team-members/instances/one/notes/n1');

    // The operator navigates to a different member's Notes page before the deletion resolves.
    fixture.componentRef.setInput('endpoint', '/api/workspaces/ws/team-members/instances/two');
    fixture.detectChanges();
    http.expectOne('/api/workspaces/ws/team-members/instances/two/notes').flush([]);

    request.flush({}, { status: 500, statusText: 'Server Error' });
    await deletion;

    expect(view.actionError()).toBe('');
    http.verify();
  });
});
