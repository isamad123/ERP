// Hand-written client of attendance sites, geo-fences and applicability (slice S1.64a; contract "HR attendance sites API" in docs/registers/contracts.md).
// Coordinates are decimal degrees as the server answers them; a fence's boundary is answered only to holders of hrm.geo_fences.read.
import { requestJson } from './client';
import { everyRow, allNumbered } from './every-page';

export type SiteStatus = 'draft' | 'pending' | 'active' | 'inactive' | 'archived';
export const SITE_KINDS = ['office', 'branch', 'factory', 'warehouse', 'project_site', 'customer_premises', 'construction_site', 'temporary_field', 'other'] as const;

export interface Point { latitude: number; longitude: number }
export interface Geometry { shape: 'circle' | 'polygon'; center: Point | null; radiusM: number | null; vertices: Point[] }

export interface SiteRow {
  id: string; companyId: string; locationId: string; locationCode: string | null; locationName: Record<string, string> | null; kind: string; status: SiteStatus;
  effectiveFrom: string | null; effectiveTo: string | null; temporary: boolean; expiresAt: string | null; ownerUserIds: string[]; note: string | null; endReason: string | null;
  workflowInstanceId: string | null; inForceToday: boolean; boundaries: number | null; createdBy: string; rowVersion: number;
}

export interface FenceRow {
  id: string; siteId: string; fenceNo: number; versionNo: number; geometry: Geometry; label: string | null; source: string; validFrom: string; validTo: string | null;
  withdrawn: boolean; inForce: boolean; canWithdraw: boolean; rowVersion: number;
}

export interface RuleCondition { attribute: string; operator: string; values: unknown[]; field?: string; subUnits?: boolean }
export interface ApplicabilityRow {
  id: string; siteId: string; companyId: string; kind: 'primary' | 'secondary'; rule: { conditions: RuleCondition[] } | null; employmentId: string | null; precedence: number;
  validFrom: string; validTo: string | null; inForce: boolean; canRemove: boolean; rowVersion: number;
}

export interface SiteDetail {
  site: SiteRow; fences: FenceRow[] | null; applicability: ApplicabilityRow[] | null; limits: { minRadiusM: number | null; maxRadiusM: number | null };
  map: { tileUrl: string | null; attribution: string | null }; today: string;
}

export interface FenceInput { fenceNo?: number | null; shape: 'circle' | 'polygon'; center?: Point | null; radiusM?: number | null; vertices?: Point[]; validFrom?: string | null; label?: string; source?: string }
export interface Overlap { siteId: string; fenceNo: number; versionNo: number; locationCode: string | null }
export interface FenceCheckAnswer { valid: boolean; problems: Record<string, string[]>; overlaps: Overlap[]; centre?: Point }
export interface FileAnswer { valid: boolean; shapes: { name: string | null; geometry: Geometry }[]; problems: { key: string; path: string }[] }
export interface PersonLine { employmentId: string; employeeNo: string; name: string | null; role: string | null }
export interface PeopleAnswer { asOf: string; total: number; notShown: number; people: PersonLine[]; primary?: number; secondary?: number }

const query = (values: Record<string, string | undefined>) => {
  const q = Object.entries(values).filter(([, v]) => v !== undefined && v !== '').map(([k, v]) => `${k}=${encodeURIComponent(String(v))}`).join('&');
  return q ? `?${q}` : '';
};

const root = '/api/hrm/attendance';

export const sitesApi = {
  list: (filter: { companyId?: string; status?: string; kind?: string }, signal?: AbortSignal) =>
    allNumbered<SiteRow, { total: number; items: SiteRow[] }>((ask) => requestJson('GET', `${root}/sites` + query({ ...filter, page: String(ask.page), pageSize: String(ask.pageSize) }), { signal })),
  get: (id: string, signal?: AbortSignal) => requestJson<SiteDetail>('GET', `${root}/sites/${id}`, { signal }),
  create: (body: { companyId: string; locationId: string; kind: string; temporary?: boolean; expiresAt?: string | null; note?: string }) => requestJson<SiteRow>('POST', `${root}/sites`, { body }),
  update: (id: string, body: { kind?: string; note?: string; expiresAt?: string | null; rowVersion: number }) => requestJson<SiteRow>('PUT', `${root}/sites/${id}`, { body }),
  activate: (id: string, body: { from?: string | null; rowVersion: number }) => requestJson<SiteRow>('POST', `${root}/sites/${id}/activate`, { body }),
  deactivate: (id: string, body: { from?: string | null; reason: string; rowVersion: number }) => requestJson<SiteRow>('POST', `${root}/sites/${id}/deactivate`, { body }),
  archive: (id: string, body: { reason: string; rowVersion: number }) => requestJson<SiteRow>('POST', `${root}/sites/${id}/archive`, { body }),
  addFence: (siteId: string, body: FenceInput) => requestJson<{ fence: FenceRow; overlaps: Overlap[] }>('POST', `${root}/sites/${siteId}/fences`, { body }),
  withdrawFence: (id: string, rowVersion: number) => requestJson<FenceRow>('POST', `${root}/fences/${id}/withdraw`, { body: { rowVersion } }),
  checkFence: (body: FenceInput & { companyId: string; siteId?: string }) => requestJson<FenceCheckAnswer>('POST', `${root}/fences/check`, { body }),
  readFile: (companyId: string, text: string) => requestJson<FileAnswer>('POST', `${root}/fences/read-file`, { body: { companyId, text } }),
  addApplicability: (siteId: string, body: { kind: string; rule?: { conditions: RuleCondition[] } | null; employmentId?: string | null; precedence: number; validFrom: string; validTo?: string | null }) =>
    requestJson<ApplicabilityRow>('POST', `${root}/sites/${siteId}/applicability`, { body }),
  endApplicability: (id: string, validTo: string, rowVersion: number) => requestJson<ApplicabilityRow>('POST', `${root}/site-applicability/${id}/end`, { body: { validTo, rowVersion } }),
  removeApplicability: (id: string, rowVersion: number) => requestJson<null>('POST', `${root}/site-applicability/${id}/remove`, { body: { rowVersion } }),
  preview: (companyId: string, rule: { conditions: RuleCondition[] }, asOf?: string) => requestJson<PeopleAnswer>('POST', `${root}/site-applicability/preview`, { body: { companyId, rule, asOf } }),
  employees: (siteId: string, asOf?: string, signal?: AbortSignal) => requestJson<PeopleAnswer>('GET', `${root}/sites/${siteId}/employees` + query({ asOf }), { signal }),
  locations: async (companyId: string, signal?: AbortSignal) =>
    ({ items: await everyRow<{ id: string; code: string; nameI18n: Record<string, string> }>(`/api/org/locations?companyId=${encodeURIComponent(companyId)}&sort=code`, signal) }),
};
