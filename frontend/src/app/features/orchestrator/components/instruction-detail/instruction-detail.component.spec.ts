import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { StudioTabStateService } from '../../../../core/navigation/studio-tab-state.service';
import { CATALOG, instructionItem } from '../instruction-catalogue/testing/instruction-fixtures';
import { InstructionDetailComponent } from './instruction-detail.component';

describe('InstructionDetailComponent', () => {
  it('opens the Team Skill library for installed packages only', () => {
    const open = vi.fn();
    TestBed.configureTestingModule({
      imports: [InstructionDetailComponent],
      providers: [provideHttpClient(), provideHttpClientTesting(), { provide: StudioTabStateService, useValue: { open } }],
    });
    const fixture = TestBed.createComponent(InstructionDetailComponent);
    const item = instructionItem('skill:.agents/skills/studio-angular/SKILL.md', {
      type: 'skill', version: { label: '1.0.0', id: 'sha256:abc', source: 'package' },
    });
    const detail = { item, content: '# Skill', contentTruncated: false, history: [], historyStatus: CATALOG.history };
    fixture.componentRef.setInput('detail', detail);
    fixture.detectChanges();
    const host = fixture.nativeElement as HTMLElement;
    const link = () => [...host.querySelectorAll('button')].find(button => button.textContent?.trim() === 'Open Skill library');
    expect(link()).toBeDefined();
    link()?.click();
    expect(open).toHaveBeenCalledWith({ kind: 'team', teamMemberId: 'skills' });

    fixture.componentRef.setInput('detail', { ...detail, item: { ...item, version: { label: 'abc', id: 'sha256:abc', source: 'digest' } } });
    fixture.detectChanges();
    expect(link()).toBeUndefined();
  });
});
