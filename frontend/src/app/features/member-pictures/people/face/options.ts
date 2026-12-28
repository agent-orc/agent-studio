/** What a face can be made of. A stored recipe holds these names, so keep a name once it is in use. */

export const SKINS = [
  { name: 'Tone 1', tone: '#fbdcc6' },
  { name: 'Tone 2', tone: '#f3d2b3' },
  { name: 'Tone 3', tone: '#f0c9a8' },
  { name: 'Tone 4', tone: '#eebf9b' },
  { name: 'Tone 5', tone: '#d9a066' },
  { name: 'Tone 6', tone: '#c68a5c' },
  { name: 'Tone 7', tone: '#b9784f' },
  { name: 'Tone 8', tone: '#96603f' },
  { name: 'Tone 9', tone: '#7d4f35' },
  { name: 'Tone 10', tone: '#5c3826' },
] as const;

export const HAIR_COLOURS = [
  { name: 'Black', tone: '#1d1b26' },
  { name: 'Dark brown', tone: '#3a2320' },
  { name: 'Brown', tone: '#7a4a2a' },
  { name: 'Copper', tone: '#d8602f' },
  { name: 'Blond', tone: '#e0b050' },
  { name: 'Light blond', tone: '#f0d9a0' },
  { name: 'Silver', tone: '#c3c8d2' },
  { name: 'White', tone: '#eef0f4' },
  { name: 'Blue', tone: '#3f63e0' },
  { name: 'Green', tone: '#2f9d78' },
  { name: 'Pink', tone: '#d9568f' },
  { name: 'Violet', tone: '#7a5ad0' },
] as const;

/** The animal that stands for the person in the style Animals. */
export const ANIMALS = [
  { name: 'Fox', ears: 'pointed', fur: '#d9682e', light: '#fff1e2' },
  { name: 'Owl', ears: 'feathers', fur: '#8a6a4a', light: '#ecdcc0' },
  { name: 'Bear', ears: 'round', fur: '#8b5a3a', light: '#e2bf98' },
  { name: 'Cat', ears: 'pointed', fur: '#6b7080', light: '#eceef3' },
  { name: 'Dog', ears: 'hanging', fur: '#c79a5e', light: '#fdf1dc' },
  { name: 'Rabbit', ears: 'long', fur: '#cdbfae', light: '#fffaf2' },
  { name: 'Panda', ears: 'round', fur: '#f2f2f0', light: '#ffffff' },
  { name: 'Raccoon', ears: 'round', fur: '#8e95a3', light: '#eef0f4' },
  { name: 'Frog', ears: 'eyes', fur: '#5fa052', light: '#dcefc0' },
  { name: 'Penguin', ears: 'none', fur: '#28324a', light: '#ffffff' },
  { name: 'Tiger', ears: 'round', fur: '#e8983a', light: '#fff3df' },
  { name: 'Wolf', ears: 'pointed', fur: '#59647a', light: '#dfe4ee' },
] as const;

const names = <const T extends readonly { readonly name: string }[]>(
  items: T,
): readonly T[number]['name'][] => items.map(({ name }) => name);

/** The named features of a face with their choices, in display order. */
export const FACE_FEATURES = {
  skin: names(SKINS),
  hair: [
    'Bald',
    'Short',
    'Side part',
    'Curls',
    'Bob',
    'Bun',
    'Long, straight',
    'Long, wavy',
    'Ponytail',
    'Quiff',
    'Afro',
    'Brush cut',
    'Fringe',
    'Two braids',
    'Beanie',
    'Headscarf',
    'Twists',
    'Hair at the sides',
  ],
  hairColour: names(HAIR_COLOURS),
  eyes: ['Dots', 'Big', 'Almond', 'Laughing', 'Narrow', 'Tired'],
  brows: ['Arched', 'Flat', 'Strong', 'Angular', 'Fine'],
  nose: ['Hook', 'Line', 'Button', 'Wedge', 'Wide'],
  mouth: ['Smile', 'Laugh', 'Crooked', 'Straight', 'Open', 'Strict', 'Smirk'],
  beard: ['None', 'Stubble', 'Full beard', 'Moustache', 'Goatee'],
  glasses: ['None', 'Round', 'Square', 'Cat eye', 'Half rim', 'Dark'],
  clothes: ['Suit', 'Hoodie', 'Work jacket', 'Turtleneck', 'V-neck', 'Tie', 'Dungarees', 'Blazer'],
  extra: [
    'Nothing',
    'Headset',
    'Earrings',
    'Freckles',
    'Necklace',
    'Badge',
    'Headphones',
    'Pencil',
    'Scarf',
  ],
  animal: names(ANIMALS),
} as const;

/** The proportions of a face, each from 0 to 1. */
export const FACE_PROPORTIONS = ['width', 'length', 'chin', 'eyeDistance', 'sternness'] as const;

/** How many colour places a palette has. The place of a face picks its background and clothes. */
export const COLOUR_PLACES = 6;
