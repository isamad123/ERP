// Hand-written client of the field journeys (slice S1.81a, CR-199 Part A; contract "HR field journeys API" in docs/registers/contracts.md). A position is answered only to a holder of
// hrm.location_evidence.read; this client keeps none anywhere but in the memory of the query that asked for it.
import { requestJson } from './client';
import type { MapSite, Precision } from './location';
import type { RuleCondition } from './sites';

export interface JourneyPerson { employmentId: string; employeeNo: string; name: string | null }
export interface JourneyStop {
  eventId: string; kind: 'punch' | 'task'; event: string | null; workDate: string; capturedAt: string; result: string; atFieldDuty: boolean; siteId: string | null; syncedLater: boolean; taskNo: string | null;
  taskTitle: string | null; distanceM: number | null; latitude: number | null; longitude: number | null; accuracyM: number | null; cell: string | null;
}
export interface Journey {
  employmentId: string; employeeNo: string; from: string; to: string; precision: Precision; evidence: boolean; exact?: boolean; truncated: boolean; days: { date: string; assigned: boolean }[]; sites: MapSite[];
  map: { tileUrl: string | null; attribution: string | null }; stops: JourneyStop[];
}
export type JourneyTarget = 'employees' | 'rule' | 'unit';
export interface JourneyAssignment {
  id: string; seriesId: string; versionNo: number; targetKind: JourneyTarget; employmentIds: string[]; rule: { conditions: RuleCondition[] } | null;
  ruleWords: { label: string; names: Record<string, string> }[]; orgUnitId: string | null;
  unitName: Record<string, string> | null; includeSubUnits: boolean; peopleCount: number; note: string | null; validFrom: string; validTo: string | null;
  state: 'planned' | 'active' | 'ended' | 'withdrawn'; current: boolean; changeWaiting: boolean; waitingPeople?: number; rowVersion: number;
}
export interface JourneyAssignments { today: string; approvalAbove: number | null; truncated: boolean; items: JourneyAssignment[]; people: JourneyPerson[] }
export interface JourneyWrite {
  companyId: string; targetKind: JourneyTarget; employmentIds?: string[]; rule?: { conditions: RuleCondition[] }; orgUnitId?: string; includeSubUnits?: boolean; validFrom: string | null; validTo: string | null;
  note: string | null; rowVersion?: number;
}
export interface JourneyPreview { total: number; inAll?: number; notShown: number; includesYou: boolean; needsSecondPerson: boolean; people: JourneyPerson[] }

const BASE = '/api/hrm/attendance';
const query = (values: Record<string, string | undefined>) => Object.entries(values).flatMap(([k, v]) => (v ? [`${k}=${encodeURIComponent(v)}`] : [])).join('&');

export const journeysApi = {
  people: (companyId: string, date: string | undefined, signal?: AbortSignal) =>
    requestJson<{ date: string; total: number; people: JourneyPerson[] }>('GET', `${BASE}/journeys/people?${query({ companyId, date })}`, { signal }),
  journey: (q: { employmentId: string; date: string | undefined; precision: string | undefined; purpose: string | undefined }, signal?: AbortSignal) =>
    requestJson<Journey>('GET', `${BASE}/journeys?${query(q)}`, { signal }),
  assignments: (companyId: string, includeEnded: boolean, signal?: AbortSignal) =>
    requestJson<JourneyAssignments>('GET', `${BASE}/journey-assignments?${query({ companyId, includeEnded: includeEnded ? 'true' : undefined })}`, { signal }),
  preview: (body: JourneyWrite) => requestJson<JourneyPreview>('POST', `${BASE}/journey-assignments/preview`, { body }),
  save: (id: string | null, body: JourneyWrite) => requestJson<{ status?: string }>('POST', `${BASE}/journey-assignments${id ? `/${encodeURIComponent(id)}/change` : ''}`, { body }),
  end: (id: string, validTo: string, rowVersion: number) => requestJson<{ state: string }>('POST', `${BASE}/journey-assignments/${encodeURIComponent(id)}/end`, { body: { validTo, rowVersion } }),
};
