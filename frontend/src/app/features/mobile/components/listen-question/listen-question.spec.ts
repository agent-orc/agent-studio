import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { DecideListService, DecideQuestionService, type DecideItem, type DecideQuestion } from '../../../decide';
import { DecideOutboxService } from '../../services/decide-outbox.service';
import { MobileConnectionService } from '../../services/mobile-connection.service';
import { MobileUpdateService } from '../../services/mobile-update.service';
import { ListenQuestionComponent } from './listen-question';

const ID = 'decision-card.opened|PROJ-1|FIX-1';
const ITEM = { occurrenceId: ID, title: 'When should the websites move?' } as DecideItem;
const option = (id: string, extra: object = {}) => ({ id, label: `Option ${id}`, text: '', recommended: false, ...extra });
const QUESTION = { item: ITEM, kind: 'card', options: [option('a'), option('b')] } as unknown as DecideQuestion;

describe('ListenQuestionComponent', () => {
  let fixture: ComponentFixture<ListenQuestionComponent>;
  let send: ReturnType<typeof vi.fn>;
  let failed: { message: string; repeatable: boolean } | null;
  const items = signal<readonly DecideItem[]>([]);
  const offline = signal(false);
  const goOn = vi.fn();
  const find = (id: string) => (fixture.nativeElement as HTMLElement).querySelector<HTMLElement>(`[data-testid="${id}"]`);
  const choices = () => [...(fixture.nativeElement as HTMLElement).querySelectorAll('[data-testid^="listen-option-"]')].map(button => button.textContent);

  /** The change detection runs on the fake clock, too. */
  const render = () => vi.advanceTimersByTimeAsync(50);

  async function show(question: DecideQuestion | null, waiting: readonly DecideItem[] = [ITEM]): Promise<void> {
    items.set(waiting);
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
      { provide: DecideListService, useValue: { items, find: (id: string) => items().find(item => item.occurrenceId === id) ?? null, load: () => Promise.resolve(),
        state: signal('ready'), unread: signal(0), pageState: signal({ at: 1, fromCopy: false, failed: false }) } },
      { provide: DecideQuestionService, useValue: { load: () => Promise.resolve(question) } },
      { provide: DecideOutboxService, useValue: { send, find: () => failed, forgetDraft: vi.fn() } },
      { provide: MobileConnectionService, useValue: { offline } },
      { provide: MobileUpdateService, useValue: { holdForAnswer: () => () => undefined } }] });
    fixture = TestBed.createComponent(ListenQuestionComponent);
    fixture.componentRef.setInput('occurrenceId', ID);
    fixture.componentInstance.goOn.subscribe(goOn);
    await render();
  }

  beforeEach(() => {
    vi.useFakeTimers();
    send = vi.fn(() => Promise.resolve({ kind: 'sent' }));
    failed = null;
    offline.set(false);
    goOn.mockClear();
  });
  afterEach(() => {
    TestBed.resetTestingModule();
    vi.useRealTimers();
  });

  it('sends a choice only after a tap and the time to undo it, then goes on', async () => {
    await show(QUESTION);
    expect(choices()).toEqual(['Option a', 'Option b']);
    await vi.advanceTimersByTimeAsync(60_000);
    expect(send).not.toHaveBeenCalled();
    find('listen-option-b')!.click();
    await vi.advanceTimersByTimeAsync(4900);
    expect(send).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(200);
    expect(send).toHaveBeenCalledExactlyOnceWith(QUESTION, { optionIds: ['b'], instruction: '' });
    expect(goOn).toHaveBeenCalledOnce();
  });

  it('shows the choices again after "Undo"', async () => {
    await show(QUESTION);
    find('listen-option-a')!.click();
    await render();
    find('mobile-undo-button')!.click();
    await vi.advanceTimersByTimeAsync(10_000);
    expect(send).not.toHaveBeenCalled();
    expect(choices()).toHaveLength(2);
  });

  it('stops with the reason when the answer was not taken', async () => {
    send = vi.fn(() => Promise.resolve({ kind: 'changed' }));
    failed = { message: 'This question has changed. Please look again.', repeatable: false };
    await show(QUESTION);
    find('listen-option-a')!.click();
    await vi.advanceTimersByTimeAsync(5200);
    expect(find('listen-problem')!.textContent).toContain('has changed');
    expect(choices()).toEqual([]);
    expect(find('listen-open-question')!.getAttribute('href')).toContain('#/m/decide/');
    expect(goOn).not.toHaveBeenCalled();
  });

  it.each([
    ['a permission', { kind: 'approval' }], ['several answers', { multiple: true }], ['a text to write', { options: [option('a', { asksInstruction: true })] }],
    ['a blocked question', { blocked: 'Only the Owner can answer.' }],
  ])('leads to Decide for %s', async (_, change) => {
    await show({ ...QUESTION, ...change } as DecideQuestion);
    expect(choices()).toEqual([]);
    expect(find('listen-open-question')).not.toBeNull();
  });

  it('goes on at once when the question does not wait any more', async () => {
    await show(null, []);
    expect(goOn).toHaveBeenCalledOnce();
  });

  it('says so when the question was answered on Decide meanwhile', async () => {
    await show(QUESTION);
    items.set([]);
    await render();
    expect(choices()).toEqual([]);
    expect(find('listen-answered')).not.toBeNull();
    expect(find('listen-later')!.textContent).toBe('Go on');
    expect(goOn).not.toHaveBeenCalled();
  });

  it('sends nothing without a connection', async () => {
    offline.set(true);
    await show(QUESTION);
    expect((find('listen-option-a') as HTMLButtonElement).disabled).toBe(true);
    expect(find('listen-problem')!.textContent).toContain('offline');
  });
});
