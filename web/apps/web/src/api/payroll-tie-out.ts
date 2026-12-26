// Hand-written client of the monthly tie-out page (slice S1.83f, FR-KRN-QAS-02). Amounts are exact decimal text; nothing is worked out in the browser.
import { requestJson } from './client';

export type TieOutWord = 'agrees' | 'not_finished' | 'differs';
export interface TieOutLine {
  code: string; key: string | null; nameI18n: Record<string, string> | null; currencyCode: string | null; unit: 'money' | 'days' | 'hours'; figures: { source: string; amount: string }[];
  heldBack: string | null; difference: string; status: TieOutWord; placeKind: 'run' | 'batch' | 'employee' | 'loan' | 'total'; placeCount: number;
  places: { label: string | null; difference: string; unfinished: boolean }[];
}
export interface TieOutAnswer {
  companyId: string; month: string; hidden: boolean; status: TieOutWord | 'nothing' | null; openRuns: { id: string; runNo: string; kind: string; status: string }[]; lines: TieOutLine[];
}

export const tieOutApi = {
  month: (companyId: string, month: string, signal?: AbortSignal) =>
    requestJson<TieOutAnswer>('GET', `/api/hrm/payroll-tie-out?companyId=${encodeURIComponent(companyId)}&month=${encodeURIComponent(month)}`, { signal }),
};
