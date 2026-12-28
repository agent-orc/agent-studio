import { ellipse } from '../../drawing/geometry';
import type { Face } from '../models/face.model';
import type { PeopleStyle } from '../models/people-style.model';
import { extraBehindHead, extraInFront, glasses } from './accessories';
import { animalHead } from './animal-head';
import { beard, moustache } from './beard';
import { clothes } from './clothes';
import { brows, eyes, mouth, nose } from './expression';
import { figureContext, type FigureContext } from './figure-context';
import { coversEars, hairBehindHead, hairInFront } from './hair';
import { filled, type Part } from './parts';
import { onBothSides } from './path';

const NECK = 'M84 130L116 130L116 160C116 172 84 172 84 160Z';

/** The parts of a person or an animal, from back to front. */
export function figureParts(face: Face, style: PeopleStyle): Part[] {
  const figure = figureContext(face, style);
  const person = !figure.isAnimal;
  return [
    ...(person ? hairBehindHead(figure) : []),
    filled('neck', 'skinShade', NECK),
    ...clothes(face),
    ...extraBehindHead(figure),
    ...(person ? humanHead(figure) : animalHead(figure)),
    ...cheeks(figure, style),
    ...eyes(figure),
    ...(person ? [nose(figure)] : []),
    ...brows(figure),
    ...mouth(figure),
    ...(person ? [...moustache(figure), ...hairInFront(figure)] : []),
    ...glasses(figure),
    ...extraInFront(figure),
  ];
}

function humanHead(figure: FigureContext): Part[] {
  const { face, headWidth, headPath, headShadePath, detailed } = figure;
  return [
    ...(coversEars(face)
      ? []
      : [filled('ear', 'skin', onBothSides(ellipse(99 - headWidth, 98, 7, 11)))]),
    filled('head', 'skin', headPath),
    ...(detailed ? [filled('shade', 'skinShade', headShadePath, 0.5)] : []),
    ...beard(figure),
  ];
}

const cheeks = ({ face, detailed, headWidth }: FigureContext, { drawing }: PeopleStyle): Part[] =>
  detailed && (drawing === 'Soft' || face.mouth === 'Laugh')
    ? [filled('cheek', 'cheek', onBothSides(ellipse(100 - headWidth * 0.62, 112, 7, 4.5)), 0.45)]
    : [];
