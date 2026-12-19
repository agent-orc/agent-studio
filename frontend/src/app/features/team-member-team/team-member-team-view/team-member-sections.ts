import { computed, linkedSignal, type Signal } from '@angular/core';

interface TeamMemberSectionRoute {
  memberId: string | null;
  workspaceId?: string;
  notes: 'notes' | null;
  reportId?: string;
}

export function teamMemberSections(
  route: () => TeamMemberSectionRoute,
  noteEndpoint: Signal<string | null>,
  memoryEndpoint: Signal<string | null>,
) {
  const options = computed(() => [
    { value: 'feed', label: 'Feed' }, { value: 'reports', label: 'Reports' },
    { value: 'proposals', label: 'Proposals' },
    ...(noteEndpoint() ? [{ value: 'notes', label: 'Memory' }] as const : []),
    ...(memoryEndpoint() ? [{ value: 'decisions', label: 'Decisions' }, { value: 'log', label: 'Log' }] as const : []),
    { value: 'budget', label: 'Budget' }, { value: 'sheet', label: 'Sheet' },
    { value: 'charter', label: 'Charter' }, { value: 'history', label: 'History' },
  ] as const);
  const selection = linkedSignal<TeamMemberSectionRoute, ReturnType<typeof options>[number]['value']>({
    source: route,
    computation: (next, previous) => {
      if (next.notes) return next.notes;
      if (next.reportId) return 'reports';
      return previous && previous.source.memberId === next.memberId && previous.source.workspaceId === next.workspaceId
        ? previous.value : 'feed';
    },
  });
  const selected = computed(() => {
    const section = selection();
    return section === 'notes' && !noteEndpoint() ? 'feed' : section;
  });

  return { options, selection, selected };
}
