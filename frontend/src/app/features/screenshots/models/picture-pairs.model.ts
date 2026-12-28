/** Matching pictures from before and after a change, from `GET /api/tasks/{id}/picture-pairs`. */
export interface TaskPicturePairsResponse {
  jobId: string;
  pairs: PicturePair[];
}

/** Same view, width and theme, once before and once after. */
export interface PicturePair {
  view: string;
  /** Viewport width in pixels. */
  width: number;
  /** `light`, `dark`, or null when the file name states no theme. */
  theme: string | null;
  before: PairedPicture;
  after: PairedPicture;
  /** Up to four changed places, ordered by number. */
  marks: PictureMark[];
}

export interface PairedPicture {
  /** Always begins with `results/`. */
  path: string;
  url: string;
  width: number | null;
  height: number | null;
}

interface PictureMark {
  number: number;
  /** In percent of the picture. */
  rect: { x: number; y: number; width: number; height: number };
  before: string;
  after: string;
}
