import { signal } from '@angular/core';
import { vi } from 'vitest';
import type { OperatorConfirmationLevelView } from '../models/confirmation-level.model';

export function levelView(overrides: Partial<OperatorConfirmationLevelView> = {}): OperatorConfirmationLevelView {
  return {
    operation: 'card.archive',
    title: 'Archive a card without unintegrated delivery, with a written reason',
    tier: 'T1',
    level: 'free',
    defaultLevel: 'free',
    changeable: true,
    floor: 'free',
    refusedToOperatorSessions: false,
    changedAt: null,
    changedBy: null,
    ...overrides,
  };
}

/** A small catalogue across the page's groups, with a fixed row, a floor and one earlier change. */
export function levelCatalogue(): OperatorConfirmationLevelView[] {
  return [
    levelView({ operation: 'observe', title: 'Read board', tier: 'T0', changeable: false }),
    levelView(),
    levelView({ operation: 'card.accept-override', title: 'Accept a card with an override', tier: 'T2', level: 'click', defaultLevel: 'click', floor: 'click' }),
    levelView({ operation: 'card.archive-override', title: 'Archive a card with an override', tier: 'T2' }),
    levelView({ operation: 'gate.rerun', title: 'Re-run a gate', changedAt: '2026-12-06T10:00:00Z', changedBy: 'usr_owner' }),
    levelView({ operation: 'production.promote', title: 'Promote a commit', level: 'click', defaultLevel: 'click' }),
    levelView({ operation: 'project.route-request.apply', title: 'Confirm one scoped route operation', tier: 'T2' }),
    levelView({ operation: 'access.change', title: 'Change access', tier: 'T2', level: 'second-factor', defaultLevel: 'second-factor', changeable: false }),
    levelView({ operation: 'secrets.change', title: 'Change secrets', tier: 'T2', level: 'second-factor', defaultLevel: 'second-factor', refusedToOperatorSessions: true }),
  ];
}

/** A signal-backed stand-in for ConfirmationLevelsService. */
export function fakeConfirmationLevelsService(levels: OperatorConfirmationLevelView[] = levelCatalogue()) {
  return {
    levels: signal<readonly OperatorConfirmationLevelView[]>(levels),
    state: signal<'idle' | 'loading' | 'ready' | 'denied' | 'error'>('ready'),
    error: signal<string | null>(null),
    saving: signal(false),
    saveError: signal<string | null>(null),
    load: vi.fn(() => Promise.resolve()),
    save: vi.fn(() => Promise.resolve(true)),
  };
}
