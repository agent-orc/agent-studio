import { FACE_FEATURES, ANIMALS, HAIR_COLOURS, SKINS } from '../face/options';
import type { Face } from '../models/face.model';
import type { PeopleStyle } from '../models/people-style.model';
import { darker, hexToLab, labToHex, lighter, mix } from './oklab';
import { PALETTES } from './palettes';

/** The colours that a style gives to the parts of one face. */
export interface RoleColours {
  readonly background: string;
  readonly backgroundDark: string;
  readonly skin: string;
  readonly skinShade: string;
  readonly hair: string;
  readonly hairShine: string;
  readonly brow: string;
  readonly cloth: string;
  readonly clothDark: string;
  readonly light: string;
  readonly accent: string;
  readonly accentDark: string;
  readonly gold: string;
  readonly ink: string;
  readonly iris: string;
  readonly white: string;
  readonly cheek: string;
  readonly lip: string;
  readonly lipLight: string;
  readonly throat: string;
  readonly frame: string;
  readonly device: string;
  readonly freckle: string;
  readonly headwear: string;
  readonly headwearDark: string;
  readonly fur: string;
  readonly furLight: string;
  readonly furDark: string;
  readonly beak: string;
}

export type ColourRole = keyof RoleColours;

/** The sliders change these colours only a little, so that a person stays recognisable. */
const NATURAL = new Set<string>([
  'skin',
  'skinShade',
  'hair',
  'hairShine',
  'brow',
  'lip',
  'freckle',
  'fur',
  'furLight',
  'furDark',
] satisfies ColourRole[]);

const IRIS = ['#3b6ea8', '#4a7a4a', '#6b4a2a', '#5a6b7a'];
const STUDIO_HEADWEAR = ['#2c50d0', '#0f7a83', '#f2a600', '#35654c', '#e0602a', '#23305e'];
const STUDIO_FRAMES = ['#2c50d0', '#23305e', '#8f1f3c', '#6a4fb0', '#23305e', '#0f7a83'];
const SILVER_WHITE_OR_LIGHT_BLOND = new Set<Face['hairColour']>(['Light blond', 'Silver', 'White']);

export function roleColours(face: Face, style: PeopleStyle): RoleColours {
  const place = face.colourPlace;
  const { backgrounds, cloths, ink } = named(PALETTES, style.palette);
  const studio = style.palette === 'Studio';
  const skinIndex = FACE_FEATURES.skin.indexOf(face.skin);
  const darkSkin = skinIndex > 6;
  const skin = named(SKINS, face.skin).tone;
  const hair = named(HAIR_COLOURS, face.hairColour).tone;
  const animal = named(ANIMALS, face.animal);
  const background = backgrounds[place];
  const cloth = cloths[place];
  const nextCloth = cloths[(place + 1) % 6];
  const accent = nextCloth === cloth ? backgrounds[(place + 3) % 6] : nextCloth;
  const headwear = studio ? STUDIO_HEADWEAR[place] : accent;
  const darkFrame = face.hairColour === 'Black' || darkSkin;
  const colours: RoleColours = {
    background,
    backgroundDark: mix(background, cloth, 0.28),
    skin,
    skinShade: darkSkin ? mix(skin, '#1c0f0a', 0.3) : mix(skin, '#8a4a2c', 0.27),
    hair,
    hairShine: lighter(hair, 0.3),
    brow: SILVER_WHITE_OR_LIGHT_BLOND.has(face.hairColour) ? darker(hair, 0.35) : hair,
    cloth,
    clothDark: darker(cloth, 0.32),
    light: '#f6f3ec',
    accent,
    accentDark: darker(accent, 0.25),
    gold: '#f2b84e',
    ink,
    iris: IRIS[(skinIndex + FACE_FEATURES.hairColour.indexOf(face.hairColour)) % IRIS.length],
    white: '#ffffff',
    cheek: '#ee7f6d',
    lip: darkSkin ? '#3f1f18' : '#8c3b3b',
    lipLight: '#f6d9c4',
    throat: '#7a2e2e',
    frame: darkFrame ? '#1b1b22' : studio ? STUDIO_FRAMES[place] : cloths[(place + 5) % 6],
    device: '#20242f',
    freckle: mix(skin, '#a8502a', 0.5),
    headwear,
    headwearDark: darker(headwear, 0.14),
    fur: animal.fur,
    furLight: animal.light,
    furDark: darker(animal.fur, 0.38),
    beak: '#f0a03a',
  };
  return withSliders(colours, style);
}

function withSliders(colours: RoleColours, style: PeopleStyle): RoleColours {
  const saturation = 0.25 + (style.colour / 50) * 0.75 - Math.max(0, style.colour - 50) / 125;
  const contrast = 0.55 + (style.contrast / 50) * 0.45;
  const between = (low: number, value: number) => Math.min(1.08, Math.max(low, value));
  const adjusted = Object.entries(colours).map(([role, colour]: [string, string]) => {
    if (role === 'white') return [role, colour];
    const natural = NATURAL.has(role);
    const s = natural ? between(0.35, saturation) : saturation;
    const c = natural ? between(0.8, contrast) : contrast;
    const [lightness, a, b] = hexToLab(colour);
    return [
      role,
      labToHex([Math.min(1, Math.max(0, 0.62 + (lightness - 0.62) * c)), a * s, b * s]),
    ];
  });
  return Object.fromEntries(adjusted) as RoleColours;
}

function named<T extends { readonly name: string }>(items: readonly T[], name: string): T {
  const item = items.find((candidate) => candidate.name === name);
  if (!item) throw new RangeError(`Unknown name: ${name}`);
  return item;
}
