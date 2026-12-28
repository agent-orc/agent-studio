import type { DrawingStyle } from '../models/people-style.model';
import { drawFlat } from './flat';

export const ANIMALS_IN_CLOTHES: DrawingStyle = {
  name: 'Animals',
  description: 'Animals in clothes, without skin and hair.',
  draw: drawFlat,
  canBeHandDrawn: true,
};
