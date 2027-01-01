import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { of } from 'rxjs';
import { FocusGraphService } from '../focus-graph.service';
import { RelatedLayoutComponent } from './related-layout';

describe('RelatedLayoutComponent', () => {
  it('ignores a neighbourhood reply without nodes and edges instead of failing the page', async () => {
    TestBed.resetTestingModule();
    await TestBed.configureTestingModule({
      imports: [RelatedLayoutComponent],
      providers: [
        provideZonelessChangeDetection(),
        { provide: FocusGraphService, useValue: { read: () => of({ project: 'demo' }) } },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(RelatedLayoutComponent);
    fixture.componentRef.setInput('focus', 'card:AGT-1');
    fixture.componentRef.setInput('project', 'demo');
    fixture.detectChanges();
    await fixture.whenStable();

    expect(() => fixture.componentInstance.sections()).not.toThrow();
    expect(fixture.componentInstance.sections()).toEqual([]);
    expect(fixture.nativeElement.querySelector('[data-testid="related-panel"]')).toBeNull();
  });

  it('renders no lineage row while the page has no trail (AGT-5021)', async () => {
    TestBed.resetTestingModule();
    await TestBed.configureTestingModule({
      imports: [RelatedLayoutComponent],
      providers: [
        provideZonelessChangeDetection(),
        { provide: FocusGraphService, useValue: { read: () => of({ project: 'demo', nodes: [], edges: [], lineage: [] }) } },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(RelatedLayoutComponent);
    fixture.componentRef.setInput('focus', 'card:AGT-1');
    fixture.componentRef.setInput('project', 'demo');
    fixture.detectChanges();
    await fixture.whenStable();

    expect(fixture.nativeElement.querySelector('[data-testid="page-lineage"]')).toBeNull();
  });
});
