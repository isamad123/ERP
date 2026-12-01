// Hand-written client of the contribution summary, the "who may be missing" list and the gratuity figure (slices S1.37a Build items 2 and 6, S1.37b Build items 7, 9 and 10;
// FR-HRM-PAY-20, -26, FR-HRM-CMP-07, GHR-06). Everything is worked out by the server: amounts arrive as JSON numbers of at most four decimals and are shown through the money
// formatter as exact decimal strings, never calculated here. A salary-class amount the person may not read is absent from the answer (never a zero).
import { requestJson } from './client';

const enc = encodeURIComponent;
const query = (values: Record<string, string | number | null | undefined>): string => {
  const parts = Object.entries(values).filter(([, v]) => v !== null && v !== undefined && v !== '').map(([k, v]) => `${k}=${enc(String(v))}`);
  return parts.length === 0 ? '' : `?${parts.join('&')}`;
};

export interface RunChoice { id: string; runNo: string; status: string; currencyCode: string; companyId?: string }

export interface RegionTotal { region: string | null; employees: number; employee?: number | null; employer?: number | null }
export interface SchemeTotal { scheme: string; purpose: string; employees: number; complete: boolean; employee?: number | null; employer?: number | null; regions: RegionTotal[] }
export interface ShareRow {
  employmentId: string; employeeNo: string | null; scheme: string; purpose: string; region: string | null;
  base?: number | null; employeeRate?: number | null; employerRate?: number | null; employee?: number | null; employer?: number | null;
}
export interface ContributionSummary {
  runId: string; runNo: string; companyId: string; status: string; currencyCode: string; schemes: SchemeTotal[]; total: number; page: number; pageSize: number; items: ShareRow[];
}

export interface MissingItem { employmentId: string; employeeNo: string | null; scheme: string; reasons: string[] }
export interface MissingAnswer { companyId: string; asOf: string; schemes: string[]; total: number; items: MissingItem[] }

export interface GratuityAnswer {
  employmentId: string; employeeNo: string; asOf: string; serviceStart?: string | null; serviceEnd?: string | null; separationKind?: string | null;
  status: 'calculated' | 'not_entitled' | 'rule_missing' | 'incomplete' | string; reasonKey?: string | null; policyCode?: string | null; policyVersionId?: string | null;
  preview: boolean; serviceYears?: number | null; serviceMonths?: number | null; serviceDays?: number | null; countedYears?: number | null; currencyCode?: string | null;
  amountsShown: boolean; amount?: number | null; wage?: number | null; steps?: string[];
}

export const contributionsApi = {
  /** The runs the person may read (the generated list of pay runs), to choose one whose contributions to see. */
  runs: async (signal?: AbortSignal): Promise<RunChoice[]> => (await requestJson<{ items: RunChoice[] }>('GET', '/api/hrm/pay-runs?limit=100', { signal })).items,
  summary: (run: string, scheme: string | null, page: number, signal?: AbortSignal) =>
    requestJson<ContributionSummary>('GET', `/api/hrm/pay/contributions${query({ run, scheme, page, pageSize: 100 })}`, { signal }),
  missing: (companyId: string, scheme: string | null, signal?: AbortSignal) =>
    requestJson<MissingAnswer>('GET', `/api/hrm/pay/contributions/missing${query({ companyId, scheme })}`, { signal }),
  gratuity: (employmentId: string, asOf: string | null, policyVersionId: string | null, signal?: AbortSignal) =>
    requestJson<GratuityAnswer>('GET', `/api/hrm/employments/${enc(employmentId)}/gratuity${query({ asOf, policyVersionId })}`, { signal }),
};
