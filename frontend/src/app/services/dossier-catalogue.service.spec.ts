import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { DOSSIER_FIXTURE, DOSSIER_FIXTURE_KEY } from '../../testing/dossier-references';
import { DossierCatalogueService } from './dossier-catalogue.service';
import { resolveDossierReference, type DossierList } from './dossier-reference.util';
import { JobsHubClient } from './jobs-hub-client.service';
import { ProjectDocsService } from './project-docs.service';

describe('DossierCatalogueService', () => {
  const url = '/api/workbenches';
  const listUrl = '/api/workbenches?view=index';
  const LISTED = { projectName: 'Demo', id: 'decision-cards', key: DOSSIER_FIXTURE_KEY, title: 'Decision cards',
    status: 'decision-pending', column: 'decide', phase: 'decision-ready', valid: true, entryPath: DOSSIER_FIXTURE.workbench.entryPath,
    updatedAtUtc: '2026-09-01T00:00:00Z', openDecisionCount: 1 };
  let catalogue: DossierCatalogueService;
  let docs: ProjectDocsService;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    catalogue = TestBed.inject(DossierCatalogueService);
    docs = TestBed.inject(ProjectDocsService);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('shares in-flight and completed workspace reads while preserving project-scoped requests', () => {
    const overview = vi.fn();
    const index = vi.fn();
    docs.getWorkbenchOverview().subscribe(overview);
    catalogue.ensureLoaded().subscribe(index);
    docs.getDossierList().subscribe();
    http.expectOne(url).flush({ items: [DOSSIER_FIXTURE] });
    http.expectOne(listUrl).flush({ items: [LISTED] });
    expect(overview).toHaveBeenCalledWith({ items: [DOSSIER_FIXTURE] });
    expect(resolveDossierReference(DOSSIER_FIXTURE_KEY, index.mock.calls[0][0])?.title).toBe('Decision cards');

    docs.getWorkbenchOverview().subscribe(overview);
    catalogue.ensureLoaded().subscribe(index);
    http.expectNone(url);
    http.expectNone(listUrl);
    expect(overview).toHaveBeenCalledTimes(2);
    expect(index).toHaveBeenCalledTimes(2);
    docs.getWorkbenchOverview('Demo').subscribe();
    http.expectOne(request => request.url === url && request.params.get('project') === 'Demo').flush({ items: [] });
  });

  it('reloads after a hub change and keeps a late response from restoring the old catalogue', () => {
    const received = vi.fn<(list: DossierList) => void>();
    docs.getDossierList().subscribe(received);
    const oldRequest = http.expectOne(listUrl);

    TestBed.inject(JobsHubClient).workbenchCatalogueRevision.update(revision => revision + 1);
    TestBed.tick();
    const archived = { ...LISTED, title: 'Renamed decisions', status: 'archived' };
    http.expectOne(listUrl).flush({ items: [archived] });
    oldRequest.flush({ items: [LISTED] });
    expect(received).toHaveBeenCalledExactlyOnceWith({ items: [archived] });
    expect(resolveDossierReference(DOSSIER_FIXTURE_KEY, catalogue.index())?.title).toBe('Renamed decisions');
  });

  it('leaves references unresolved on failure and retries on a later read', () => {
    const index = vi.fn();
    catalogue.ensureLoaded().subscribe(index);
    http.expectOne(listUrl).flush(null, { status: 503, statusText: 'Unavailable' });
    expect(index.mock.calls[0][0].size).toBe(0);

    docs.getDossierList().subscribe();
    http.expectOne(listUrl).flush({ items: [LISTED] });
    expect(resolveDossierReference(DOSSIER_FIXTURE_KEY, catalogue.index())?.title).toBe('Decision cards');
  });

  it('reads only the small list for references and counts, and drops the full overview on a change (AGT-5641)', () => {
    catalogue.ensureLoaded().subscribe();
    http.expectOne(listUrl).flush({ items: [LISTED] });
    http.expectNone(url);
    expect(catalogue.list()?.items[0].openDecisionCount).toBe(1);

    docs.getWorkbenchOverview().subscribe();
    http.expectOne(url).flush({ items: [DOSSIER_FIXTURE] });
    catalogue.invalidate();
    http.expectOne(listUrl).flush({ items: [LISTED] });
    http.expectNone(url);
    expect(catalogue.overviewDropped()).toBe(true);
    docs.getWorkbenchOverview().subscribe();
    http.expectOne(url).flush({ items: [DOSSIER_FIXTURE] });
    expect(catalogue.overviewDropped()).toBe(false);
  });

  it('takes the full overview of a server that does not know the small list', () => {
    catalogue.ensureLoaded().subscribe();
    http.expectOne(listUrl).flush({ items: [DOSSIER_FIXTURE] });
    expect(catalogue.list()?.items[0]).toMatchObject({ projectName: 'Demo', id: 'decision-cards', title: 'Decision cards' });
    expect(resolveDossierReference(DOSSIER_FIXTURE_KEY, catalogue.index())?.title).toBe('Decision cards');
  });
});
