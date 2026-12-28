/** Member picture drawings. Load them with the page that shows them, through a dynamic import. */
export {
  draw,
  drawRecipe,
  memberPictureColours,
  memberPictureSets,
  recipeShapes,
} from './member-pictures';
export type { MemberPictureRecipe } from './models/member-picture.model';
export type { Face, FaceRecipe } from './people/models/face.model';
export type { PeopleStyle } from './people/models/people-style.model';

/** Loads the set `people` as a part of its own. Call it only when the set is opened. */
export const loadPeople = () => import('./people/people');
