// Hand-written client of the pack manager (slice S1.23b; contract "Pack manager API"; FR-ADM-PKG-01, FR-KRN-CFG-02, FR-HRM-POL-06). The server decides what
// is installed, changed by the customer and in conflict; the screen shows its answers. Installs, upgrades and "take the pack value" go through these
// endpoints only, so the change log records them as the person's own, and each may answer "waiting for approval" (202).
import { requestJson } from './client';

const enc = encodeURIComponent;

export type Texts = Record<string, string>;
export interface PackContentCount { type: string; count: number }
export interface PackUpdate { version: string; releasedAt: string; releaseNotes: Texts; compatible: boolean; licensed: boolean }

export interface InstalledPack {
  packId: string;
  kind: string;
  country: string | null;
  title: Texts;
  version: string;
  previousVersion: string | null;
  installedAt: string;
  upgradedAt: string | null;
  compatibleFrom: string;
  compatibleTo: string | null;
  compatible: boolean;
  releaseNotes: Texts;
  contents: PackContentCount[];
  overridden: number;
  conflicts: number;
  retired: number;
  updates: PackUpdate[];
}

export interface AvailablePack {
  packId: string;
  kind: string;
  country: string | null;
  title: Texts;
  version: string;
  releasedAt: string;
  releaseNotes: Texts;
  licensed: boolean;
  compatible: boolean;
  contents: PackContentCount[];
}

export interface PendingPackChange { requestId: string; action: 'install' | 'upgrade' | 'take_value'; packId: string; version: string | null; itemId: string | null; requestedAt: string; mine: boolean;
  /** Of an object: which, and how it would be settled. `outdated`: the pack offers another value since, so this request can only be refused. */
  key?: string | null; resolution?: Resolution | null; outdated?: boolean }

export interface PackManagerView { productVersion: string; installed: InstalledPack[]; available: AvailablePack[]; pending: PendingPackChange[]; approvalRequired: boolean }

export type JsonValue = string | number | boolean | null | JsonValue[] | { [key: string]: JsonValue };

export interface PackItem {
  id: string;
  type: string;
  key: string;
  companyId: string | null;
  companyCode: string | null;
  version: string;
  changed: boolean;
  packValue: Record<string, JsonValue> | null;
  customerValue: Record<string, JsonValue> | null;
  conflictVersion: string | null;
  conflictValue: Record<string, JsonValue> | null;
  retiredIn: string | null;
  /** The pack's own validation record of this object (who checked it, their qualification, the date and the source); null when the pack gives none. */
  validation?: { reviewer?: string; qualification?: string; date?: string; source?: string } | null;
}

export interface PackItems { packId: string; version: string; total: number; truncated: boolean; items: PackItem[] }

/** An action's answer: applied (with the server's report) or waiting for a second person. */
export interface PackActionAnswer { status: 'applied' | 'pending'; requestId?: string; result?: { added?: number; updated?: number; kept?: number; retired?: number } }

export type Resolution = 'keep' | 'take_pack' | 'merge';

export const packsApi = {
  overview: () => requestJson<PackManagerView>('GET', '/api/cfg/packs'),
  items: (packId: string, changedOnly: boolean) => requestJson<PackItems>('GET', `/api/cfg/packs/${enc(packId)}/items${changedOnly ? '?changed=true' : ''}`),
  install: (packId: string, version: string | null, reason: string) =>
    requestJson<PackActionAnswer>('POST', '/api/cfg/packs/install', { body: { packId, version, reason: reason.trim() || null } }),
  upgrade: (packId: string, version: string, reason: string) =>
    requestJson<PackActionAnswer>('POST', `/api/cfg/packs/${enc(packId)}/upgrade`, { body: { version, reason: reason.trim() || null } }),
  takePackValue: (itemId: string, reason: string) =>
    requestJson<PackActionAnswer>('POST', `/api/cfg/packs/items/${enc(itemId)}/take-pack-value`, { body: { reason: reason.trim() || null } }),
  /** Settles a conflict (FR-ADM-PKG-02, R-1517): `fields` only for a merge, each field from the customer (`tenant`) or the pack. */
  resolve: (itemId: string, resolution: Resolution, fields: Record<string, 'tenant' | 'pack'> | null, reason: string) =>
    requestJson<PackActionAnswer>('POST', `/api/cfg/packs/items/${enc(itemId)}/resolve`, { body: { resolution, fields, reason: reason.trim() || null } }),
  /** What a version would add, change, keep and retire; nothing is written. */
  impact: (packId: string, version: string) => requestJson<{ counts: Record<string, number>; needsSecondApprover: boolean; items?: { key: string; warnings?: { textKey: string; value: string }[] }[] }>('GET', `/api/cfg/packs/${enc(packId)}/impact?version=${enc(version)}`),
};

/** A name in the person's language, else English, else the first one given. */
export const textOf = (texts: Texts | null | undefined, locale: string): string =>
  texts ? texts[locale] ?? texts.en ?? Object.values(texts)[0] ?? '' : '';

/**
 * A pack object's value in plain words for the diff view: names per language become the person's language, other values are shown as they are
 * stored. Field names are the pack format's own (pack data, not screen text).
 */
export function describeValue(value: Record<string, JsonValue> | null, locale: string, other: Record<string, JsonValue> | null = null, language: (code: string) => string = (code) => code): string {
  if (!value) return '';
  return Object.entries(value).map(([field, v]) => `${field}: ${tell(v, other?.[field], locale, language)}`).join(' · ');
}

/** A value beside the one it is compared with: when the two would read the same and are not, what differs is named. */
const tell = (v: JsonValue, other: JsonValue | undefined, locale: string, language: (code: string) => string): string =>
  other !== undefined && JSON.stringify(v) !== JSON.stringify(other) && show(v, locale) === show(other, locale) ? describeField(v, other, locale, language)[0] : show(v, locale);

/** One field of the two values of a conflict, told apart: a text in every language that differs, anything else as it is stored. */
export function describeField(a: JsonValue | undefined, b: JsonValue | undefined, locale: string, language: (code: string) => string): [string, string] {
  const texts = (v: JsonValue | undefined): v is Texts => typeof v === 'object' && v !== null && !Array.isArray(v) && Object.keys(v).every((k) => k === 'en' || k === 'ur');
  if (texts(a) && texts(b)) {
    const codes = ['en', 'ur'].filter((k) => a[k] !== b[k]);
    const side = (v: Texts) => codes.map((k) => `${language(k)}: ${v[k] ?? '–'}`).join(' · ');
    return [side(a), side(b)];
  }
  const plain = (v: JsonValue | undefined) => (v === undefined ? '–' : show(v, locale));
  return plain(a) === plain(b) ? [JSON.stringify(a) ?? '–', JSON.stringify(b) ?? '–'] : [plain(a), plain(b)];
}

function show(v: JsonValue, locale: string): string {
  if (v === null) return '—';
  if (typeof v !== 'object') return String(v);
  if (Array.isArray(v)) return v.map((x) => show(x, locale)).join(', ');
  const keys = Object.keys(v);
  if (keys.length > 0 && keys.every((k) => k === 'en' || k === 'ur')) return textOf(v as Texts, locale);
  return JSON.stringify(v);
}
