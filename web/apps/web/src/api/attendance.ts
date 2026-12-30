// Hand-written client of attendance capture (slice S1.27a; contract "HR attendance capture API"). The person of a punch is the signed-in
// user's own employment, chosen by the server; the screens only say which direction. Every answer is shown as confirmed by the server.
import { requestJson } from './client';
import { everyRow } from './every-page';

export interface MyDayEvent { id: string; eventAt: string; direction: string; source: string; isDuplicate: boolean }
export interface MyDay {
  employments: { employmentId: string; companyId: string; employeeNo: string }[];
  employmentId: string | null;
  companyId: string | null;
  needsCompany: boolean;
  today: string | null;
  serverTime: string;
  next: 'in' | 'out' | null;
  events: MyDayEvent[];
  /** What applies to a check-in on this page (X1): open, kept for review, only with the phone app, or switched off by the company; null until an employment is chosen. */
  browser?: { state: 'open' | 'review' | 'phone' | 'off'; reasonRequired: boolean } | null;
}
export interface PunchResult { eventId: string; status: 'stored' | 'already_received'; eventAt: string; direction: string; source: string; isDuplicate: boolean; flagged?: boolean; review?: boolean }
/** `pinNeededFrom` only while the company introduces a PIN and the person has none yet (G21). */
export interface KioskResult { punch: PunchResult; firstName: string; pinNeededFrom?: string | null }
export interface QrCode { code: string; companyId: string; locationId: string; windowSeconds: number; expiresAt: string; serverTime: string }

/** A client-made key: a retried request punches once. */
export const newKey = (): string => crypto.randomUUID();

export const attendanceApi = {
  myDay: (companyId?: string | null, signal?: AbortSignal) =>
    requestJson<MyDay>('GET', '/api/hrm/attendance/my-day' + (companyId ? `?companyId=${encodeURIComponent(companyId)}` : ''), { signal }),
  punch: (direction: 'in' | 'out', idempotencyKey: string, companyId?: string | null, reason?: string) =>
    requestJson<PunchResult>('POST', '/api/hrm/attendance/punch', { body: { direction, idempotencyKey, companyId: companyId ?? undefined, ...(reason ? { reason } : {}) } }),
  qrPunch: (code: string, direction: 'in' | 'out', idempotencyKey: string) =>
    requestJson<PunchResult>('POST', '/api/hrm/attendance/qr-punch', { body: { code, direction, idempotencyKey } }),
  kioskPunch: (companyId: string, badgeNo: string, direction: 'in' | 'out', idempotencyKey: string, pin?: string) =>
    requestJson<KioskResult>('POST', '/api/hrm/attendance/kiosk/punch', { body: { companyId, badgeNo, direction, idempotencyKey, ...(pin ? { pin } : {}) } }),
  qrCode: (companyId: string, locationId: string, signal?: AbortSignal) =>
    requestJson<QrCode>('GET', `/api/hrm/attendance/qr-code?companyId=${encodeURIComponent(companyId)}&locationId=${encodeURIComponent(locationId)}`, { signal }),
  /** The places a gate screen may show a code for: the account of the screen reads nothing else of the organisation (G1, R-3269). */
  gateLocations: (companyId: string, signal?: AbortSignal) =>
    requestJson<{ items: { id: string; code: string; nameI18n: Record<string, string> }[] }>('GET', `/api/hrm/attendance/qr-locations?companyId=${encodeURIComponent(companyId)}`, { signal }),
  locations: async (companyId: string, signal?: AbortSignal) =>
    ({ items: await everyRow<{ id: string; code: string; nameI18n: Record<string, string> }>(`/api/org/locations?companyId=${encodeURIComponent(companyId)}`, signal) }),
};
