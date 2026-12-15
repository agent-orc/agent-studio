import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { DOSSIER_FIXTURE, DOSSIER_FIXTURE_KEY } from '../../testing/dossier-references';
import type { WorkbenchOverview } from '../models/project-docs.model';
import { DossierCatalogueService } from './dossier-catalogue.service';
import { resolveDossierReference } from './dossier-reference.util';
import { JobsHubClient } from './jobs-hub-client.service';
import { ProjectDocsService } from './project-docs.service';

describe('DossierCatalogueService', () => {
  const url = '/api/workbenches';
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
    http.expectOne(url).flush({ items: [DOSSIER_FIXTURE] });
    expect(overview).toHaveBeenCalledWith({ items: [DOSSIER_FIXTURE] });
    expect(resolveDossierReference(DOSSIER_FIXTURE_KEY, index.mock.calls[0][0])?.title).toBe('Decision cards');

    docs.getWorkbenchOverview().subscribe(overview);
    catalogue.ensureLoaded().subscribe(index);
    http.expectNone(url);
    expect(overview).toHaveBeenCalledTimes(2);
    expect(index).toHaveBeenCalledTimes(2);
    docs.getWorkbenchOverview('Demo').subscribe();
    http.expectOne(request => request.url === url && request.params.get('project') === 'Demo').flush({ items: [] });
  });

  it('reloads after a hub change and keeps a late response from restoring the old catalogue', () => {
    const received = vi.fn<(overview: WorkbenchOverview) => void>();
    docs.getWorkbenchOverview().subscribe(received);
    const oldRequest = http.expectOne(url);

    TestBed.inject(JobsHubClient).workbenchCatalogueRevision.update(revision => revision + 1);
    TestBed.tick();
    const archived = { ...DOSSIER_FIXTURE,
      workbench: { ...DOSSIER_FIXTURE.workbench, title: 'Renamed decisions', status: 'archived' } };
    http.expectOne(url).flush({ items: [archived] });
    oldRequest.flush({ items: [DOSSIER_FIXTURE] });
    expect(received).toHaveBeenCalledExactlyOnceWith({ items: [archived] });
    expect(resolveDossierReference(DOSSIER_FIXTURE_KEY, catalogue.index())?.title).toBe('Renamed decisions');
  });

  it('leaves references unresolved on failure and retries on a later read', () => {
    const index = vi.fn();
    catalogue.ensureLoaded().subscribe(index);
    http.expectOne(url).flush(null, { status: 503, statusText: 'Unavailable' });
    expect(index.mock.calls[0][0].size).toBe(0);

    docs.getWorkbenchOverview().subscribe();
    http.expectOne(url).flush({ items: [DOSSIER_FIXTURE] });
    expect(resolveDossierReference(DOSSIER_FIXTURE_KEY, catalogue.index())?.title).toBe('Decision cards');
  });
});
