// Pure rules of the console's customer screens (slice S1.17b): filters, byte sizes, the wizard's checks and the entitlement change's body. No server call here.
import type { CustomerFilters, EntitlementChange, ProvisionBody } from './api';

export const STATUSES = ['active', 'suspended', 'provisioning', 'offboarding'] as const;
export const EDITIONS = ['starter', 'business', 'enterprise'] as const;
export const LICENCE_STATES = ['active', 'warning', 'grace', 'read_only', 'locked', 'none'] as const;
export const HEALTHS = ['healthy', 'attention', 'critical'] as const;
export const SORTS = ['code', 'name', 'status', 'region', 'cluster', 'edition', 'users', 'storage', 'licence', 'version', 'activity', 'health'] as const;
export const SIZE_PROFILES = ['micro', 'sme', 'mid', 'enterprise'] as const;

/** A filter set without empty entries, the form the server and a saved view both take. */
export function cleanFilters(filters: CustomerFilters): CustomerFilters {
  const out: CustomerFilters = {};
  for (const [key, value] of Object.entries(filters) as [keyof CustomerFilters, string | boolean | undefined][]) {
    if (value === undefined || value === '' || value === 'any' || value === false) continue;
    (out as Record<string, string | boolean>)[key] = typeof value === 'string' ? value.trim() : value;
  }

  return out;
}

export function sameFilters(a: CustomerFilters, b: CustomerFilters): boolean {
  return JSON.stringify(Object.entries(cleanFilters(a)).sort()) === JSON.stringify(Object.entries(cleanFilters(b)).sort());
}

/** Storage as a number and a unit key (the screen formats the number in the person's numerals). */
export function sizeOf(bytes: number | null): { value: number; unit: 'B' | 'KB' | 'MB' | 'GB' | 'TB' } | null {
  if (bytes === null) return null;
  const units = ['B', 'KB', 'MB', 'GB', 'TB'] as const;
  let value = bytes;
  let index = 0;
  while (value >= 1024 && index < units.length - 1) { value /= 1024; index += 1; }
  return { value: Math.round(value * 10) / 10, unit: units[index] ?? 'B' };
}

const CODE = /^[a-z][a-z0-9]{1,29}$/;
const HOST = /^(?=.{1,253}$)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,}$/;
const EMAIL = /^[^\s@]+@[^\s@]+\.[^\s@.]+$/;

export interface WizardDraft {
  code: string; name: string; legalName: string; countryCode: string; currencyCode: string; sizeProfile: string; cluster: string; regionCode: string;
  hosts: string; adminEmail: string; adminName: string; signed: string;
}

export const EMPTY_WIZARD: WizardDraft = { code: '', name: '', legalName: '', countryCode: 'PK', currencyCode: 'PKR', sizeProfile: 'sme', cluster: '', regionCode: '', hosts: '', adminEmail: '', adminName: '', signed: '' };

export type WizardStep = 'details' | 'cluster' | 'edition' | 'domain' | 'admin' | 'review';
export const WIZARD_STEPS: readonly WizardStep[] = ['details', 'cluster', 'edition', 'domain', 'admin', 'review'];

/** The message keys of what is wrong with a step's fields (empty when the step may be left). */
export function stepProblems(step: WizardStep, d: WizardDraft): string[] {
  const bad: string[] = [];
  switch (step) {
    case 'details':
      if (!CODE.test(d.code)) bad.push('code');
      if (!d.name.trim()) bad.push('name');
      if (!d.legalName.trim()) bad.push('legalName');
      if (!/^[A-Za-z]{2}$/.test(d.countryCode)) bad.push('countryCode');
      if (!/^[A-Za-z]{3}$/.test(d.currencyCode)) bad.push('currencyCode');
      if (!(SIZE_PROFILES as readonly string[]).includes(d.sizeProfile)) bad.push('sizeProfile');
      break;
    case 'cluster':
      if (!d.cluster) bad.push('cluster');
      break;
    case 'domain':
      if (hostsOf(d.hosts).length === 0 || hostsOf(d.hosts).some((h) => !HOST.test(h))) bad.push('hosts');
      break;
    case 'admin':
      if (!EMAIL.test(d.adminEmail.trim())) bad.push('adminEmail');
      if (!d.adminName.trim()) bad.push('adminName');
      break;
    case 'review':
      if (!d.signed.trim()) bad.push('signed');
      else {
        try {
          const parsed = JSON.parse(d.signed) as { payload?: { tenant?: string }; signature?: string };
          if (parsed.payload?.tenant !== d.code || !parsed.signature) bad.push('signed');
        } catch {
          bad.push('signed');
        }
      }
      break;
    default:
      break;
  }

  return bad;
}

export const hostsOf = (text: string): string[] => text.split(/[\s,]+/).map((h) => h.trim().toLowerCase()).filter(Boolean);

export function provisionBody(d: WizardDraft): ProvisionBody {
  return {
    code: d.code.trim(), name: d.name.trim(), legalName: d.legalName.trim(), regionCode: d.regionCode, countryCode: d.countryCode.trim().toUpperCase(), currencyCode: d.currencyCode.trim().toUpperCase(),
    sizeProfile: d.sizeProfile, cluster: d.cluster, hosts: hostsOf(d.hosts), adminEmail: d.adminEmail.trim(), adminName: d.adminName.trim(), signedEntitlementJson: d.signed,
  };
}

export interface ChangeDraft {
  modules: string; limits: string; addons: string; expiresAt: string; clearExpiry: boolean; maintenanceExpiresAt: string; clearMaintenance: boolean; edition: string; effectiveFrom: string; reason: string;
}

export const EMPTY_CHANGE: ChangeDraft = { modules: '', limits: '', addons: '', expiresAt: '', clearExpiry: false, maintenanceExpiresAt: '', clearMaintenance: false, edition: '', effectiveFrom: '', reason: '' };

const list = (text: string): string[] => text.split(/[\s,]+/).map((x) => x.trim()).filter(Boolean);

/** "users.named=40, storage.gb=20" → numbers; null when a part is not a whole number. */
export function parseLimits(text: string): Record<string, number> | null {
  const out: Record<string, number> = {};
  for (const part of text.split(/[,\n]+/).map((p) => p.trim()).filter(Boolean)) {
    const match = /^([a-z][a-z0-9_.]*)\s*=\s*(\d{1,12})$/.exec(part);
    const [, key, count] = match ?? [];
    if (!key || !count) return null;
    out[key] = Number(count);
  }

  return out;
}

/** The change the server takes: only what the person filled in (an empty box keeps the value in force). */
export function changeBody(d: ChangeDraft): EntitlementChange | null {
  const limits = parseLimits(d.limits);
  if (limits === null) return null;
  const body: EntitlementChange = { reason: d.reason.trim() };
  if (d.modules.trim()) body.modules = list(d.modules);
  if (Object.keys(limits).length > 0) body.limits = limits;
  if (d.addons.trim()) body.addons = list(d.addons);
  if (d.clearExpiry) body.clearExpiry = true;
  else if (d.expiresAt) body.expiresAt = d.expiresAt;
  if (d.clearMaintenance) body.clearMaintenance = true;
  else if (d.maintenanceExpiresAt) body.maintenanceExpiresAt = d.maintenanceExpiresAt;
  if (d.edition) body.edition = d.edition;
  if (d.effectiveFrom) body.effectiveFrom = d.effectiveFrom;
  return body;
}
