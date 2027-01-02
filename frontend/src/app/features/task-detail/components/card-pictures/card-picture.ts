import type { PictureMark } from '../../../screenshots';

/** All pictures of a card grouped into scenes, `GET /api/tasks/{id}/pictures` (AGT-5869). */
export interface CardPicturesView {
  /** The first scene is the one Overview shows; the others follow by name. */
  scenes: CardScene[];
}

/** All pictures of one view. */
export interface CardScene {
  /** Stands in the address of the gallery. */
  id: string;
  title: string;
  /** What changed, from the marks of the delivery. */
  description: string | null;
  /** The latest attempt first. */
  pictures: CardPicture[];
}

export type PictureStage = 'before' | 'after';
export type PictureDevice = 'desktop' | 'phone';
export type PictureTheme = 'light' | 'dark';

export interface CardPicture {
  /** Always begins with `results/`. */
  path: string;
  url: string;
  stage: PictureStage;
  device: PictureDevice;
  /** Viewport width in pixels. */
  viewWidth: number | null;
  theme: PictureTheme | null;
  width: number | null;
  height: number | null;
  sizeBytes: number;
  /** Whether the visual review judged this picture. */
  seen: 'yes' | 'no' | 'not-recorded';
  takenAt: string;
  /** The latest attempt of the agent when the picture was taken; null before the first. */
  attempt: number | null;
  /** `real`, `mocked`, `pinned`, `composite` or `unlabeled`. */
  source: string;
  /** The marked differences of the pair this picture belongs to. */
  marks: PictureMark[];
}
