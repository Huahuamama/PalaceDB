// User preferences: the font of the table, the size of the interface text, the size of the
// table text and the colour scheme.
//
// The font and the sizes are written to localStorage rather than to the document, so a
// choice applies to every database that is opened and never shows up as an unsaved change.
// The palette is per file: it is stored in the document's side-car (`X.cdb.meta.json`) so
// two open databases can be told apart, and localStorage only remembers the fallback that a
// file without a palette of its own opens with.
//
// The colours themselves live in css/themes.css. This module only knows the ids, the
// display names and a few swatch colours for the settings window.

const KEY = 'palacedb.settings';

/**
 * The font stack the stylesheet ships with, family by family. Picking a font only moves a
 * family to the front of it, so a face that turns out not to have a glyph still falls back
 * to the system one.
 */
const SYSTEM_FONTS = ['Microsoft YaHei UI', 'Microsoft YaHei', 'Segoe UI Variable Text', 'Segoe UI'];

export const SYSTEM_STACK = SYSTEM_FONTS.map((font) => `"${font}"`).join(', ') + ', system-ui, sans-serif';

/** Palettes offered in the settings window, in the order they are shown. */
export const SCHEMES = [
  { id: 'light', name: 'Daylight', hint: 'Light', dark: false, swatch: ['#eef1f6', '#ffffff', '#3b6ef5'] },
  { id: 'dark', name: 'Midnight', hint: 'Dark', dark: true, swatch: ['#1e1f22', '#2a2c30', '#5b9dff'] },
  { id: 'graphite', name: 'Graphite', hint: 'Dark', dark: true, swatch: ['#17181a', '#242629', '#8b93a1'] },
  { id: 'ocean', name: 'Deep Sea', hint: 'Dark', dark: true, swatch: ['#0d1526', '#17233c', '#4d8dff'] },
  { id: 'sand', name: 'Sandstone', hint: 'Light', dark: false, swatch: ['#f4ede0', '#fffdf8', '#b0743a'] },
  { id: 'rose', name: 'Blush', hint: 'Light', dark: false, swatch: ['#fdf0f4', '#fffbfc', '#e2557f'] },
  { id: 'lilac', name: 'Lilac', hint: 'Light', dark: false, swatch: ['#f4f1fc', '#fdfcff', '#8b5cf6'] },
  { id: 'olive', name: 'Olive', hint: 'Light', dark: false, swatch: ['#eef1e4', '#fbfdf5', '#6b8e23'] },
  { id: 'mint', name: 'Mint', hint: 'Light', dark: false, swatch: ['#eaf6f2', '#fbfefd', '#14a37f'] },
];

export const DEFAULTS = Object.freeze({ gridFont: '', uiFontSize: 15, gridFontSize: 14, scheme: 'light' });

export const UI_SIZE = Object.freeze({ min: 12, max: 20, step: 1 });
export const GRID_SIZE = Object.freeze({ min: 10, max: 20, step: 1 });

/** Families installed on this machine, as sent by the host: `[{ family, label, han }]`. */
let fontChoices = [];

/**
 * Remembers the font list that came with the start-up information.
 *
 * It is empty in a plain browser, where the setting still works but the list cannot be
 * filled - the window then shows the system default only, and a font chosen earlier is
 * offered back as a plain name.
 */
export function setFontChoices(list) {
  fontChoices = Array.isArray(list)
    ? list.filter((item) => item && typeof item.family === 'string' && item.family.trim())
      .map((item) => ({
        family: item.family.trim(),
        label: String(item.label || item.family),
        han: item.han === true,
      }))
    : [];
}

export function getFontChoices() {
  return fontChoices;
}

/**
 * A font family name goes into a CSS string, so anything that could end the string or the
 * declaration is dropped rather than escaped.
 */
function cleanFont(value) {
  if (typeof value !== 'string') return '';
  const name = value.replace(/["'\\,;{}()<>]/g, '').trim();
  return name.length > 0 && name.length <= 80 ? name : '';
}

function clampTo(value, min, max, fallback) {
  const number = Math.round(Number(value));
  if (!Number.isFinite(number)) return fallback;
  return Math.min(max, Math.max(min, number));
}

export function isDarkScheme(id) {
  const scheme = SCHEMES.find((item) => item.id === id);
  return scheme ? scheme.dark : false;
}

export function schemeName(id) {
  const scheme = SCHEMES.find((item) => item.id === id);
  return scheme ? scheme.name : DEFAULTS.scheme;
}

/** Reads anything (a stored blob, a half-filled draft) into a usable settings object. */
export function normalize(raw) {
  const source = raw && typeof raw === 'object' ? raw : {};
  return {
    // `uiFont` is what the first version of this setting was called, when it repainted the
    // whole window. The choice is taken over as the table font instead of being dropped.
    gridFont: cleanFont(source.gridFont || source.uiFont),
    uiFontSize: clampTo(source.uiFontSize, UI_SIZE.min, UI_SIZE.max, DEFAULTS.uiFontSize),
    gridFontSize: clampTo(source.gridFontSize, GRID_SIZE.min, GRID_SIZE.max, DEFAULTS.gridFontSize),
    scheme: SCHEMES.some((item) => item.id === source.scheme) ? source.scheme : DEFAULTS.scheme,
  };
}

export function loadSettings() {
  try {
    return normalize(JSON.parse(localStorage.getItem(KEY) || '{}'));
  } catch {
    // A corrupt value must not stop the window from opening.
    return { ...DEFAULTS };
  }
}

export function saveSettings(settings) {
  try {
    localStorage.setItem(KEY, JSON.stringify(normalize(settings)));
  } catch {
    /* storage may be unavailable; the choice still applies to this session */
  }
}

export function isDefault(settings) {
  const current = normalize(settings);
  return current.gridFont === DEFAULTS.gridFont
    && current.uiFontSize === DEFAULTS.uiFontSize
    && current.gridFontSize === DEFAULTS.gridFontSize
    && current.scheme === DEFAULTS.scheme;
}

/**
 * Writes the chosen table font, the sizes and the palette onto the document.
 *
 * Only the table follows the font choice: `--font-grid` is read by the grid and the settings
 * preview, while menus, dialogs and the toolbar keep the shipped `--font-ui` stack. The
 * chosen family only goes in front of that stack, so a character the face does not have
 * falls back to the system font instead of turning into a box. With no choice the inline
 * value is removed entirely and the stylesheet's own stack applies.
 *
 * Row and header heights are derived from the table font size instead of being fixed: a row
 * has to stay tall enough for two lines of text, so a bigger font would otherwise clip
 * the second line and put the selection box in the wrong place.
 */
export function applyAppearance(settings) {
  const root = document.documentElement;
  const ui = settings.uiFontSize;
  const table = settings.gridFontSize;

  const font = cleanFont(settings.gridFont);
  if (font) {
    // The chosen family leads and is not repeated further down, so picking the family the
    // stack already starts with leaves the stack exactly as it was.
    const rest = SYSTEM_FONTS
      .filter((name) => name.toLowerCase() !== font.toLowerCase())
      .map((name) => `"${name}"`);
    root.style.setProperty('--font-grid', [`"${font}"`, ...rest].join(', ') + ', system-ui, sans-serif');
  } else {
    root.style.removeProperty('--font-grid');
  }

  root.style.setProperty('--font-size', `${ui}px`);
  root.style.setProperty('--font-size-small', `${Math.max(10, Math.round(ui * 0.87))}px`);
  root.style.setProperty('--grid-font-size', `${table}px`);
  root.style.setProperty('--row-height', `${Math.round(table * 2.72)}px`);
  root.style.setProperty('--head-height', `${Math.round(table * 2.58)}px`);
  // The row number only needs three digits, so the gutter is narrow and clips anything
  // longer instead of taking space away from the table.
  root.style.setProperty('--gutter-width', `${Math.max(24, Math.round(table * 2))}px`);

  document.body.dataset.scheme = settings.scheme;
  // `theme-dark` still marks the dark family. The dark rules, the menu wording and the
  // native form controls are shared; only the palette above tells the schemes apart.
  document.body.classList.toggle('theme-dark', isDarkScheme(settings.scheme));
}
