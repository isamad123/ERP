// The page design of the letterhead part (slice S1.74c, FR-KRN-DOC-06, R-1711): the choices a person makes on the designer become the body of the
// letterhead, with the choices kept in a comment so the designer can open them again. A body that no longer matches its comment was edited by hand
// in the text editor and is left to the text editor.
export const PAGE_SIZES = ['A4', 'Letter', 'Legal'] as const;
export const ORIENTATIONS = ['portrait', 'landscape'] as const;
export const FONTS = ['default', 'sans', 'nastaliq'] as const;
export const ALIGNS = ['start', 'center', 'end'] as const;
export const MARGINS = [10, 15, 18, 20, 25] as const;
export const SIZES = [9, 10, 11, 12, 14] as const;
/** The template body limit is 200 KB by default, so a logo stays well inside it. */
export const MAX_LOGO_BYTES = 60 * 1024;

export interface PageDesign {
  header: string; footer: string; align: (typeof ALIGNS)[number]; pageSize: (typeof PAGE_SIZES)[number];
  orientation: (typeof ORIENTATIONS)[number]; margin: number; fontSize: number; font: (typeof FONTS)[number]; logo: string | null;
}

export const NEW_DESIGN: PageDesign = { header: '', footer: '', align: 'start', pageSize: 'A4', orientation: 'portrait', margin: 18, fontSize: 11, font: 'default', logo: null };

const FAMILIES: Record<PageDesign['font'], string> = { default: '', sans: "'Noto Sans',sans-serif", nastaliq: "'Noto Nastaliq Urdu',serif" };
const MARK = 'erp-design:';
const LOGO = /<img class="erp-logo" alt="" style="[^"]*" src="(data:image\/(?:png|jpeg);base64,[A-Za-z0-9+/=]+)">/;

const html = (text: string) => text.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/\r?\n/g, '<br>');
const encode = (value: unknown) => btoa(Array.from(new TextEncoder().encode(JSON.stringify(value)), (b) => String.fromCharCode(b)).join(''));
const decode = (text: string): unknown => JSON.parse(new TextDecoder().decode(Uint8Array.from(atob(text), (c) => c.charCodeAt(0))));

export function buildLetterhead(design: PageDesign): string {
  const { logo, ...choices } = design;
  const cell = 'border:0';
  const image = logo ? `<img class="erp-logo" alt="" style="max-height:24mm;max-width:100%" src="${logo}">` : '';
  const family = FAMILIES[design.font] ? `;font-family:${FAMILIES[design.font]}` : '';
  return [
    `<!-- ${MARK}${encode(choices)} -->`,
    `<style>@page{size:${design.pageSize} ${design.orientation};margin:${design.margin}mm}body{font-size:${design.fontSize}pt${family}}</style>`,
    '<table style="border:0;width:100%">',
    `<thead><tr><td style="${cell};padding:0 0 6mm;text-align:${design.align}">${image}<div>${html(design.header)}</div></td></tr></thead>`,
    `<tfoot><tr><td style="${cell};padding:6mm 0 0;text-align:${design.align};font-size:9pt"><div>${html(design.footer)}</div></td></tr></tfoot>`,
    `<tbody><tr><td style="${cell};padding:0">{{ content }}</td></tr></tbody>`,
    '</table>',
  ].join('\n');
}

const within = <T,>(list: readonly T[], value: unknown): value is T => list.includes(value as T);

/** The choices of a letterhead the designer made; null for a letterhead written or changed by hand. */
export function parseLetterhead(body: string): PageDesign | null {
  const found = new RegExp(`^<!-- ${MARK}([A-Za-z0-9+/=]+) -->`).exec(body);
  if (!found?.[1]) return null;
  try {
    const c = decode(found[1]) as Partial<PageDesign>;
    if (typeof c.header !== 'string' || typeof c.footer !== 'string' || !within(ALIGNS, c.align) || !within(PAGE_SIZES, c.pageSize) || !within(ORIENTATIONS, c.orientation)
      || !within<number>(MARGINS, c.margin) || !within<number>(SIZES, c.fontSize) || !within(FONTS, c.font)) return null;
    const design: PageDesign = { header: c.header, footer: c.footer, align: c.align, pageSize: c.pageSize, orientation: c.orientation, margin: c.margin, fontSize: c.fontSize, font: c.font, logo: LOGO.exec(body)?.[1] ?? null };
    return buildLetterhead(design) === body ? design : null;
  } catch {
    return null;
  }
}
