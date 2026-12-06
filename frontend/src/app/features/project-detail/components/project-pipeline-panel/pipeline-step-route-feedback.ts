import { signal, type Signal } from '@angular/core';
import type { PipelineType } from '../../../task-pipeline';

export interface StepRouteFeedback {
  message: string;
  error: boolean;
}

export class PipelineStepRouteFeedback {
  private readonly messages = signal<ReadonlyMap<string, StepRouteFeedback>>(new Map());

  constructor(private readonly project: Signal<string>, private readonly pipelineType: Signal<PipelineType>) {}

  forStep(stepId: string): StepRouteFeedback | undefined {
    return this.messages().get(this.key(this.project(), this.pipelineType(), stepId));
  }

  set(project: string, pipelineType: PipelineType, stepId: string, message?: string | null, error = false): void {
    const key = this.key(project, pipelineType, stepId);
    this.messages.update(messages => {
      const updated = new Map(messages);
      if (message) updated.set(key, { message, error });
      else updated.delete(key);
      return updated;
    });
  }

  private key(project: string, pipelineType: PipelineType, stepId: string): string {
    return JSON.stringify([project, pipelineType, stepId]);
  }
}
