import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { Judgement } from './round-widget';

export const JUDGEMENT_TONES: Readonly<Record<Judgement, StatusTone>> = { good: 'success', watch: 'warning', worse: 'danger', same: 'neutral' };
