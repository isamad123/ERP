// Colour contrast for the native theme (WCAG 2.x relative luminance), shared by the tenant-branding check of the app and the unit tests (S1.65c item 19; MUX-05, MUX-06).
const HEX = /^#([0-9a-f]{6})$/i;

export const isHexColour = (value: unknown): value is string => typeof value === 'string' && HEX.test(value);

function luminance(hex: string): number {
  const m = HEX.exec(hex);
  if (!m) throw new Error('not a #rrggbb colour');
  const [r, g, b] = [0, 2, 4].map((i) => parseInt((m[1] as string).slice(i, i + 2), 16) / 255).map((c) => (c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4));
  return 0.2126 * (r as number) + 0.7152 * (g as number) + 0.0722 * (b as number);
}

/** Contrast ratio of two #rrggbb colours, 1 to 21. */
export function contrastRatio(a: string, b: string): number {
  const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x) as [number, number];
  return (hi + 0.05) / (lo + 0.05);
}
