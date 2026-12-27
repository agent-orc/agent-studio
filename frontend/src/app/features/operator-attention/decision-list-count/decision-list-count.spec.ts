import { TestBed } from '@angular/core/testing';
import { DecisionListCountComponent } from './decision-list-count';

describe('DecisionListCountComponent', () => {
  function render(shown: number, total: number | undefined) {
    const fixture = TestBed.createComponent(DecisionListCountComponent);
    const set = (inputs: Record<string, unknown>) => {
      for (const [name, value] of Object.entries(inputs)) fixture.componentRef.setInput(name, value);
      fixture.detectChanges();
    };
    set({ shown, total, noun: 'result files' });
    const host: HTMLElement = fixture.nativeElement;
    document.body.appendChild(host);
    return { fixture, host, set };
  }

  it.each([[3, 3], [3, undefined]])('renders nothing for a complete list (%s of %s)', (shown, total) => {
    expect(render(shown, total).host.textContent?.trim()).toBe('');
  });

  it('asks for the rest, reports pending and confirms with focus when the list is complete', () => {
    const { fixture, host, set } = render(50, 1204);
    const requested = vi.fn();
    fixture.componentInstance.allRequested.subscribe(requested);
    expect(host.textContent).toContain('50 of 1,204 result files');
    const button = host.querySelector('button')!;
    button.focus();
    button.click();
    set({ loading: true });
    expect(requested).toHaveBeenCalledTimes(1);
    expect(button.disabled).toBe(true);

    set({ shown: 1204, loading: false });
    const status = host.querySelector<HTMLElement>('[role="status"]')!;
    expect(status.textContent).toContain('All 1,204 result files shown');
    expect(document.activeElement).toBe(status);
  });

  it('does not carry the confirmation over to the list of another decision', () => {
    const { host, set } = render(50, 120);
    host.querySelector('button')!.click();
    set({ shown: 4, total: 4 });
    expect(host.textContent?.trim()).toBe('');
  });
});
