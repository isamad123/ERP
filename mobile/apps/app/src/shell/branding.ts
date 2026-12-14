// Tenant branding from the policy answer (S1.65c item 19; FR-HRM-MOB-10): logo, name and primary colour, applied within the token rules. A colour that fails the
// contrast rules is refused and the default is used; a logo is taken from the company's own host only (the app fetches nothing from another host).
import { contrastRatio, isHexColour, theme } from '@erp/mobile-theme';
import type { ThemeName } from '@erp/mobile-theme';
import { hasControl } from './text';

export interface Branding {
  name: string | null;
  /** #rrggbb, passed the contrast check for the theme it was checked against; null = the default. */
  primary: string | null;
  /** https path on the company's own host (the transport's host), never another host. */
  logoPath: string | null;
}

export const defaultBranding: Branding = { name: null, primary: null, logoPath: null };

const NAME = /^[^<>]{1,40}$/u;

/** Text on the primary colour must reach 4.5:1 and the colour itself 3:1 against the page (a button boundary, MUX-05). */
export function primaryAllowed(primary: string, themeName: ThemeName): boolean {
  const colours = theme.colours[themeName];
  return contrastRatio(primary, colours.colorOnPrimary) >= 4.5 && contrastRatio(primary, colours.colorBg) >= 3;
}

/**
 * Reads the policy answer's optional `branding` {name, primaryColour, logoPath}. Anything unreadable or unsafe is dropped alone (the rest still applies); the default stays.
 * The server answer does not carry branding yet (open point for the product owner): without it the app shows its default look.
 */
export function readBranding(raw: unknown, themeName: ThemeName): Branding {
  const b = (typeof raw === 'object' && raw !== null ? (raw as Record<string, unknown>).branding : null) as Record<string, unknown> | null | undefined;
  if (!b || typeof b !== 'object') return defaultBranding;
  const name = typeof b.name === 'string' && NAME.test(b.name.trim()) && !hasControl(b.name) ? b.name.trim() : null;
  const primary = isHexColour(b.primaryColour) && primaryAllowed(b.primaryColour, themeName) ? b.primaryColour.toLowerCase() : null;
  const logo = typeof b.logoPath === 'string' && /^\/[A-Za-z0-9/_.-]{1,200}$/.test(b.logoPath) && !b.logoPath.includes('..') ? b.logoPath : null;
  return { name, primary, logoPath: logo };
}
