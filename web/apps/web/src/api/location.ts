// Hand-written client of the location map, the evidence of one phone punch, the acceptable use, the purpose register, the location notices and the employee's own
// location record (slices S1.64b and S1.64c; contract "HR location API" in docs/registers/contracts.md). Positions are answered only to the person they belong to or
// to holders of hrm.location_evidence.read; this client never keeps one anywhere but in the memory of the query that asked for it (no browser storage, no log).
import { problemOf, requestJson, send } from './client';

export const LOCATION_RESULTS = ['inside', 'outside', 'accuracy_insufficient', 'location_unavailable', 'services_disabled', 'mock_suspected', 'unrecognized_location'] as const;
export type Precision = 'site' | 'grid' | 'exact';

export interface MapCentre { latitude: number; longitude: number }
export interface MapSite { siteId: string; locationId: string; code: string | null; name: Record<string, string> | null; status: string; centre: MapCentre | null }
export interface MapException { id: string; kind: string; status: string }
export interface MapPointRow {
  eventId: string; employmentId: string; employeeNo: string; workDate: string; capturedAt: string; direction: string | null; result: string; atFieldDuty: boolean; siteId: string | null;
  syncedLater: boolean; exception: MapException | null; distanceM: number | null; latitude: number | null; longitude: number | null; accuracyM: number | null; cell: string | null;
}
export interface MapCounts { points: number; people: number; inside: number; outside: number; atFieldDuty: number; exceptions: number; openExceptions: number; syncedLater: number }
export interface MapAnswer {
  companyId: string; from: string; to: string; oneDay: boolean; precision: Precision; evidence: boolean; exact?: boolean; truncated: boolean;
  map: { tileUrl: string | null; attribution: string | null }; sites: MapSite[]; counts: MapCounts; points: MapPointRow[];
}
export interface MapQuery {
  companyId: string; date?: string | undefined; from?: string | undefined; to?: string | undefined; siteId?: string | undefined; unitId?: string | undefined;
  employmentId?: string | undefined; precision?: Precision | undefined; purpose?: string | undefined;
}

export interface SiteCount { suppressed?: boolean; siteId: string | null; punches: number; people: number; inside: number; outside: number; atFieldDuty: number; exceptions: number; sentLater: number }
export interface SummaryAnswer { companyId: string; date: string; sites: MapSite[]; bySite: SiteCount[] }

export interface RiskFlags { mock_reported?: boolean; mock_seen_on_device?: boolean; clock_skew?: boolean; late_sync?: boolean; sent_later_said_online?: boolean }
export interface Evidence {
  eventId: string; employmentId: string; employeeNo: string; workDate: string; capturedAt: string; deviceTime: string | null; receivedAt: string; direction: string | null;
  duplicate: boolean | null; locationStatus: string; result: string; atFieldDuty: boolean; mode: string; policyVersionId: string; siteId: string | null; fenceId: string | null; distanceM: number | null;
  distanceBand: string | null; networkStatus: string; syncedLater: boolean; platform: string | null; appVersion: string | null; riskFlags: RiskFlags; reason: string | null;
  position: { latitude: number; longitude: number; accuracyM: number | null } | null; positionHidden?: boolean; cell: string | null; retentionUntil: string | null; purgedAt: string | null;
  purgeReason: string | null;
  exception: { id: string; kind: string; status: string; severity: string | null; review: string | null; distanceM: number | null; decidedAt: string | null } | null;
}

export interface UseAnswer { version: number; titleKey: string; bodyKey: string; acknowledged: boolean; acknowledgedAt: string | null }

export type PurposeStatus = 'to_review' | 'reviewed' | 'retired';
export interface PurposeRow {
  id: string; code: string; dataCategory: string; purpose: string; legalBasis: string | null; retentionMonths: number | null; accessRoles: string[]; reviewDate: string | null;
  note: string | null; status: PurposeStatus; reviewedAt: string | null; reviewedBy: string | null; rowVersion: number;
}
export interface PurposeRegister { canManage: boolean; missingSuggestions: number; items: PurposeRow[]; subProcessors: string[] }
export interface PurposeWrite {
  dataCategory: string; purpose: string; legalBasis: string | null; retentionMonths: number | null; accessRoles: string[]; reviewDate: string | null; note: string | null;
  status: PurposeStatus; rowVersion: number;
}

export interface NoticeText { id?: string; language: string; title: string; body: string }
export interface NoticeVersion { versionNo: number; status: 'draft' | 'published' | 'superseded'; publishedAt: string | null; acknowledgements: number; texts: NoticeText[] }

/** The notice in force no longer says what is done with positions (X1): since when, and what changed. */
export interface NoticeAge { since: string; purposeChanged: boolean; retentionChanged: boolean }

export interface OwnException { id: string; kind: string; status: string; severity: string | null; review: string | null; decidedAt: string | null }
export interface OwnLocation {
  eventId: string; workDate: string; capturedAt: string; receivedAt: string; syncedLater: boolean; direction: string | null; duplicate: boolean; result: string | null; atFieldDuty: boolean;
  distanceBand: string | null; distanceM: number | null; siteId: string | null; mode: string | null; position: { latitude: number; longitude: number; accuracyM: number | null } | null;
  exception: OwnException | null;
}
export interface OwnExceptionRow {
  id: string; workDate: string; eventId: string | null; kind: string; status: string; severity: string | null; review: string | null; distanceM: number | null; reason: string | null;
  instanceId: string | null; decidedAt: string | null; rowVersion: number; reviewStatus: string | null;
}

export const LOCATION_FLAGS = ['remote', 'field_duty', 'synced_later'] as const;
export type LocationFlag = (typeof LOCATION_FLAGS)[number];
export interface LocationPerson {
  employmentId: string; companyId: string; employeeNo: string; firstName: string; lastName: string | null; unitId: string | null; branchId: string | null; locationId: string | null;
  status: string; firstPunch: string | null; remote: boolean; fieldDuty: boolean; syncedLater: boolean;
}
export interface LocationPeoplePage { flag: string; total: number; more: boolean; items: LocationPerson[] }

const query = (values: Record<string, string | number | undefined | null>) => {
  const q = Object.entries(values).filter(([, v]) => v !== undefined && v !== null && v !== '').map(([k, v]) => `${k}=${encodeURIComponent(String(v))}`).join('&');
  return q ? `?${q}` : '';
};

const BASE = '/api/hrm/attendance';

/** Saves the file the server answered (the DPIA document) through a temporary link; nothing of it is kept. */
async function download(response: Response, fallbackName: string): Promise<void> {
  if (!response.ok) throw await problemOf(response);
  const name = /filename="?([^";]+)"?/.exec(response.headers.get('content-disposition') ?? '')?.[1] ?? fallbackName;
  const url = URL.createObjectURL(await response.blob());
  const link = document.createElement('a');
  link.href = url;
  link.download = name;
  link.click();
  URL.revokeObjectURL(url);
}

export const locationApi = {
  map: (q: MapQuery, signal?: AbortSignal) => requestJson<MapAnswer>('GET', `${BASE}/location-map${query({ ...q })}`, { signal }),
  summary: (companyId: string, date: string | undefined, signal?: AbortSignal) => requestJson<SummaryAnswer>('GET', `${BASE}/location-map/summary${query({ companyId, date })}`, { signal }),
  evidence: (eventId: string, purpose: string | undefined, signal?: AbortSignal) =>
    requestJson<Evidence>('GET', `${BASE}/location-evidence/${encodeURIComponent(eventId)}${query({ purpose })}`, { signal }),
  use: (signal?: AbortSignal) => requestJson<UseAnswer>('GET', `${BASE}/location-use`, { signal }),
  acknowledgeUse: (version: number, language: string) => requestJson<{ version: number; acknowledged: boolean }>('POST', `${BASE}/location-use/acknowledge`, { body: { version, language } }),
  register: (signal?: AbortSignal) => requestJson<PurposeRegister>('GET', `${BASE}/location-purposes/register`, { signal }),
  addSuggested: () => requestJson<{ added: number }>('POST', `${BASE}/location-purposes/suggested`),
  updatePurpose: (id: string, body: PurposeWrite) => requestJson<PurposeRow>('PUT', `${BASE}/location-purposes/${encodeURIComponent(id)}`, { body }),
  dpia: async (companyId: string, language: 'en' | 'ur') => {
    await download(await send('GET', `${BASE}/location-purposes/dpia${query({ companyId, language })}`), `location-dpia-${language}.pdf`);
  },
  notices: (companyId: string, signal?: AbortSignal) => requestJson<{ companyId: string; outdated?: NoticeAge | null; versions: NoticeVersion[] }>('GET', `${BASE}/location-notices${query({ companyId })}`, { signal }),
  draftNotice: (companyId: string, texts: NoticeText[]) => requestJson<{ versionNo: number }>('POST', `${BASE}/location-notices`, { body: { companyId, texts } }),
  publishNotice: (companyId: string, versionNo: number) => requestJson<{ versionNo: number }>('POST', `${BASE}/location-notices/publish`, { body: { companyId, versionNo } }),
  myLocations: (from: string | undefined, to: string | undefined, signal?: AbortSignal) =>
    requestJson<{ employmentId: string; from: string; to: string; items: OwnLocation[] }>('GET', `${BASE}/my-locations${query({ from, to })}`, { signal }),
  myExceptions: (signal?: AbortSignal) => requestJson<{ employmentId: string; items: OwnExceptionRow[] }>('GET', `${BASE}/my-location-exceptions`, { signal }),
  resubmit: (id: string, reason: string, rowVersion: number) =>
    requestJson<{ id: string; status: string }>('POST', `${BASE}/location-exceptions/${encodeURIComponent(id)}/resubmit`, { body: { reason, rowVersion } }),
  decide: (id: string, decision: 'accept' | 'reject', rowVersion: number) =>
    requestJson<{ id: string; status: string }>('POST', `${BASE}/location-exceptions/${encodeURIComponent(id)}/decide`, { body: { decision, rowVersion } }),
  locationPeople: (filter: { companyId?: string | undefined; unitId?: string | undefined; locationId?: string | undefined; flag: LocationFlag; limit: number; offset: number }, signal?: AbortSignal) =>
    requestJson<LocationPeoplePage>('GET', `${BASE}/dashboard/location-people${query({ ...filter })}`, { signal }),
};
