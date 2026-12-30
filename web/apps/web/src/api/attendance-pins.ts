// Client of the PIN at the shared check-in screen (slice G21, R-3403 to R-3408). No answer carries a PIN; the start codes stand only in the answer that makes them. None of the calls that send or answer a secret is
// ever a query or a mutation (their caches would keep it): the pages call them directly and keep what was typed in the state of the open form.
import { requestJson } from './client';

export type PinMode = 'off' | 'changeover' | 'required';
export type PinState = 'set' | 'waiting' | 'none';
export interface KioskRule { pin: PinMode; pinNeededFrom: string | null; shortest: number }
export interface OwnPin { applies: boolean; hasPin: boolean; chosenAt: string | null; needed: boolean; neededFrom: string | null; shortest: number | null }
export interface PinRow { employmentId: string; employeeNo: string; numbers: string[]; state: PinState; chosenAt: string | null; codeUntil: string | null; isOwn: boolean }
export interface PinList { pin: PinMode; pinNeededFrom: string | null; counts: Record<PinState, number>; total: number; items: PinRow[] }
export interface StartCode { employmentId: string; employeeNo: string; number: string; code: string; until: string }
export interface StartCodes { codes: StartCode[]; refused: { employmentId: string; error: string }[] }

const query = (values: Record<string, string | number | null | undefined>) =>
  Object.entries(values).filter(([, v]) => v !== null && v !== undefined && v !== '').map(([k, v]) => `${k}=${encodeURIComponent(String(v))}`).join('&');

export const pinsApi = {
  kiosk: (companyId: string, signal?: AbortSignal) => requestJson<KioskRule>('GET', `/api/hrm/attendance/kiosk?${query({ companyId })}`, { signal }),
  chooseAtKiosk: (companyId: string, badgeNo: string, startCode: string, pin: string) =>
    requestJson<{ chosen: boolean }>('POST', '/api/hrm/attendance/kiosk/pin', { body: { companyId, badgeNo, startCode, pin } }),
  own: (companyId: string | null, signal?: AbortSignal) => requestJson<OwnPin>('GET', `/api/hrm/attendance/my-kiosk-pin?${query({ companyId })}`, { signal }),
  chooseOwn: (companyId: string | null, pin: string) => requestJson<{ chosen: boolean }>('POST', '/api/hrm/attendance/my-kiosk-pin', { body: { companyId, pin } }),
  list: (filter: { companyId: string; state: string; search: string; limit: number; offset: number }, signal?: AbortSignal) =>
    requestJson<PinList>('GET', `/api/hrm/attendance/kiosk-pins?${query(filter)}`, { signal }),
  startCodes: (employmentIds: string[]) => requestJson<StartCodes>('POST', '/api/hrm/attendance/kiosk-pins/start-codes', { body: { employmentIds } }),
};
