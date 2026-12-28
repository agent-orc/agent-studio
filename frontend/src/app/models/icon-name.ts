/** The fixed set of names `app-icon` can draw. */
export type IconName =
  | 'inbox'
  | 'clipboard-list'
  | 'clipboard-check'
  | 'box'
  | 'play-circle'
  | 'alert-circle'
  | 'circle-dashed'
  | 'scan-check'
  | 'alert-triangle'
  | 'eye'
  | 'check-circle'
  | 'archive'
  | 'circle'
  | 'search'
  | 'globe'
  | 'paperclip'
  | 'image'
  | 'bot'
  | 'user'
  | 'tag'
  | 'hourglass'
  | 'bug'
  | 'sparkles'
  | 'file-text'
  | 'key'
  | 'users'
  | 'save'
  | 'palette'
  | 'clock'
  | 'coins'
  | 'bar-chart'
  | 'wrench'
  | 'network'
  | 'ban'
  | 'code'
  | 'asterisk'
  | 'arrow-up'
  | 'arrow-down';

/** An icon and the words beside it, kept apart so a template renders both. */
export interface IconText {
  readonly icon: IconName | null;
  readonly text: string;
}
