import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { ReadStatus } from '../../../../utils/first-load';
import type { GroupedJobs } from '../../../../models/task.model';
import type { OperatorAttentionItem } from '../../models/operator-attention.model';
import { OperatorAttentionService } from '../../services/operator-attention.service';
import { decisionQueue } from '../decision-queue';
import { decisionWaitingGroups } from '../decision-waiting';
import { DecisionWaitingListComponent } from './decision-waiting-list';

const base = { project: null, cardKey: null, cards: [], observedAt: '2026-12-23T10:40:00Z', suggestedOperations: [] };
const team = (text: string): OperatorAttentionItem => ({ ...base, id: 'team-standstill|ws|permission-ended', type: 'team-standstill',
  title: 'The team stands still', reason: `${text}\nLast line.`, teamStandstill: { workspaceId: 'ws', workspaceName: 'Studio',
    cases: [{ kind: 'permission-ended', text, instanceIds: ['quinn'] }], sinceUtc: base.observedAt, lastCompletedAtUtc: null,
    lastCompletedText: 'Last line.', renewalDuration: '7-days', canRenew: true } });
const rights: OperatorAttentionItem = { ...base, id: 'team-rights.ending|other', type: 'team-rights.ending', title: 'Team rights end', reason: 'They end soon.' };

function render() {
  const readAgain = vi.fn();
  TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting(),
    { provide: OperatorAttentionService, useValue: { readAgain } }] });
  const fixture = TestBed.createComponent(DecisionWaitingListComponent);
  const read = new ReadStatus(() => undefined);
  read.succeed();
  fixture.componentRef.setInput('read', read);
  const show = (items: OperatorAttentionItem[]) => {
    const queue = decisionQueue(items);
    fixture.componentRef.setInput('decisions', queue);
    fixture.componentRef.setInput('panels', decisionWaitingGroups(queue, { escalated: [], humanReview: [] } as unknown as GroupedJobs));
    fixture.detectChanges();
  };
  return { host: fixture.nativeElement as HTMLElement, show, readAgain };
}

describe('DecisionWaitingListComponent', () => {
  it('gives a team that stands still its own sentences and action, and other rows their reason', () => {
    const { host, show } = render();
    show([team('It ended.'), rights]);
    const rows = [...host.querySelectorAll('[data-testid="decision-waiting-row"]')];
    const still = rows.find(row => row.querySelector('app-team-standstill'))!;
    expect(rows).toHaveLength(2);
    expect(still.textContent).toContain('Studio');
    expect(still.textContent?.match(/It ended\./g)).toHaveLength(1);
    expect(still.querySelector('.waiting-actions')).toBeNull();
    expect(rows.find(row => row !== still)?.textContent).toContain('They end soon.');
  });

  it('keeps the row across a refresh and reads the facts again after a renewal', async () => {
    const { host, show, readAgain } = render();
    show([team('It ended.')]);
    const row = host.querySelector('[data-testid="decision-waiting-row"]');
    show([rights, team('It ended for two.')]);
    expect(host.querySelector('app-team-standstill')?.closest('li')).toBe(row);
    expect(row?.textContent).toContain('It ended for two.');
    host.querySelector<HTMLButtonElement>('[data-testid="team-standstill-renew"]')!.click();
    TestBed.inject(HttpTestingController).expectOne('/api/workspaces/ws/team-members/renew-grants').flush({ grants: [], skipped: [] });
    await new Promise(resolve => setTimeout(resolve));
    expect(readAgain).toHaveBeenCalledOnce();
  });
});
