/** Colours of a team: one background and one cloth colour for each colour place, and the ink. */
export interface Palette {
  readonly name: string;
  readonly backgrounds: readonly string[];
  readonly cloths: readonly string[];
  readonly ink: string;
}

export const PALETTES: readonly Palette[] = [
  {
    name: 'Studio',
    backgrounds: ['#cdd7f6', '#ffd8b5', '#c9ebd8', '#f4cdd6', '#c6e6ef', '#f5e2a4'],
    cloths: ['#23305e', '#e0602a', '#35654c', '#8f1f3c', '#0f7a83', '#6a4fb0'],
    ink: '#1f2433',
  },
  {
    name: 'Vivid',
    backgrounds: ['#3557e0', '#ff7a3d', '#13a06f', '#e0405f', '#18a5c0', '#f2b81f'],
    cloths: ['#f4f1ea', '#2a1a4a', '#ffe08a', '#1c2447', '#fff0e0', '#5a2bb0'],
    ink: '#161a2b',
  },
  {
    name: 'Earth',
    backgrounds: ['#d9c3a5', '#c98f62', '#a9b08a', '#c97b63', '#8fa3a0', '#e2c37a'],
    cloths: ['#5a3d2b', '#2f4a3f', '#7a3e26', '#3b2f3f', '#8a5a2b', '#40523a'],
    ink: '#2b211b',
  },
  {
    name: 'Night',
    backgrounds: ['#1c2545', '#3a1f3f', '#143a38', '#43202c', '#15364d', '#3b3220'],
    cloths: ['#6f8cff', '#ff9d66', '#5fd0a0', '#ff7f98', '#5fd3e6', '#f2cb5a'],
    ink: '#0c1020',
  },
  {
    name: 'Pastel',
    backgrounds: ['#e6e0fa', '#ffe6d9', '#def3e4', '#fde0ea', '#dcf0f8', '#fdf3cf'],
    cloths: ['#9d8fe0', '#f2a07a', '#7cc49a', '#e88ba8', '#74b9d6', '#d9b84e'],
    ink: '#4a4560',
  },
  {
    name: 'Blue and orange',
    backgrounds: ['#dbe4ff', '#ffe2cc', '#c2d2ff', '#ffd0ad', '#eef2ff', '#fff0e3'],
    cloths: ['#2c50d0', '#d9601a', '#1d3796', '#b8480a', '#4f74f0', '#f07f35'],
    ink: '#141d3f',
  },
  {
    name: 'Paper',
    backgrounds: ['#f3ecdd', '#efe3cf', '#e9e6d6', '#f1dfd3', '#e4e4dc', '#f4e8c6'],
    cloths: ['#3f4a5a', '#b5563a', '#5f7350', '#8a3f4a', '#3f7076', '#a5803a'],
    ink: '#33302b',
  },
  {
    name: 'Neon',
    backgrounds: ['#161327', '#0f1d2e', '#1f1029', '#0f2620', '#291023', '#23230f'],
    cloths: ['#7df9ff', '#ff5fd2', '#b388ff', '#6bff9e', '#ff8a5c', '#f9f871'],
    ink: '#0a0814',
  },
  {
    name: 'Grey with accent',
    backgrounds: ['#e8eaee', '#dfe2e8', '#eceef1', '#d9dde4', '#e4e7ec', '#f1f2f4'],
    cloths: ['#2c50d0', '#d9601a', '#1f8a5a', '#c02c48', '#0f7a83', '#6a4fb0'],
    ink: '#20242e',
  },
  {
    name: 'Forest',
    backgrounds: ['#dfe8cf', '#cfe0d2', '#ead9b8', '#b9cdb0', '#d4e4e0', '#e7e0c4'],
    cloths: ['#2f5a3a', '#7a4a22', '#1f5a5a', '#56702a', '#8a5a1f', '#3f4a2a'],
    ink: '#1e2a1f',
  },
  {
    name: 'Berry',
    backgrounds: ['#f3d5e5', '#e3d3f3', '#f9ddd5', '#d6dcf5', '#f0cbd3', '#e8e0ee'],
    cloths: ['#8a1f5a', '#5a2a90', '#c0453a', '#2f3f90', '#a0204a', '#4a3060'],
    ink: '#2a1530',
  },
  {
    name: 'Sea',
    backgrounds: ['#cfe8ee', '#b9dbe8', '#d7eee4', '#c6d8ef', '#e2f1ee', '#a9d3d6'],
    cloths: ['#0f4a66', '#e0703f', '#12706a', '#23408a', '#d9a02f', '#0b3a44'],
    ink: '#0f2530',
  },
];
