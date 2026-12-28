import type { InstructionSource, OperatorConfirmationLevel } from './operator-approval.model';

export interface OperatorBatchItem {
  index: number;
  request: { card: string; targetLane: string; reason: string; project: string | null };
  title: string;
  reservation: string | null;
  refusal: string | null;
  state: string;
  resultReason: string | null;
}
export interface OperatorBatch {
  id: string;
  actor: string;
  principalName?: string | null;
  class: string;
  instructionSource: InstructionSource;
  /** AGT-4743: the source text the agent submitted, one line; absent on older batches. */
  instructionSourceText?: string | null;
  expiresAt: string;
  state: string;
  /** The confirmation level the batch was submitted at; absent on older batches. */
  level?: OperatorConfirmationLevel | null;
  items: OperatorBatchItem[];
}
