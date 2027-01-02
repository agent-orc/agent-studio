import { type ComponentFixture, TestBed } from '@angular/core/testing';
import { CardModelPanelComponent } from './card-model-panel';

describe('CardModelPanelComponent', () => {
  let fixture: ComponentFixture<CardModelPanelComponent>;

  function render(inputs: Record<string, unknown>): HTMLElement {
    fixture = TestBed.createComponent(CardModelPanelComponent);
    for (const [name, value] of Object.entries(inputs)) fixture.componentRef.setInput(name, value);
    fixture.detectChanges();
    return fixture.nativeElement;
  }

  it('asks for another model unless it is fixed', () => {
    const element = render({ model: 'Opus 5', level: null });
    let asked = 0;
    fixture.componentInstance.changeModel.subscribe(() => asked++);
    const button = element.querySelector<HTMLButtonElement>('[data-testid="card-model-change"]')!;
    button.click();
    expect(asked).toBe(1);
    expect(element.querySelector('[data-testid="card-model-level"]')!.textContent).toBe('–');

    fixture.componentRef.setInput('disabled', true);
    fixture.detectChanges();
    expect(button.disabled).toBe(true);
  });
});
