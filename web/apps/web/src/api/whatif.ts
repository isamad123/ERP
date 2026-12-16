// Hand-written client of the what-if simulation (slice S1.75a item 1; FR-HRM-PAY-36). Everything is worked out by the server from a run's stored snapshots; nothing is saved by this call. Amounts
// arrive as exact decimal strings and are only formatted here, never calculated.
import { requestJson } from './client';

export type WhatIfKind = 'raise' | 'compensation' | 'component_version' | 'policy_version' | 'headcount';

export interface WhatIfChange {
  kind: WhatIfKind;
  from?: string;
  percent?: number;
  componentIds?: string[];
  structureId?: string;
  lines?: { componentId: string; amount?: number; percent?: number; units?: number }[];
  versionId?: string;
  employmentIds?: string[];
  remove?: string[];
  templateEmploymentId?: string;
  count?: number;
}

export interface Totals { gross: string; reimbursements: string; deductions: string; net: string; employerCost: string }
export interface LineAnswer { componentId: string; code: string; kind: string; statutory: boolean; before: string; after: string; difference: string }
export interface PersonAnswer {
  employmentId: string | null; employeeNo: string | null; hypothetical: boolean; removed: boolean; changed: boolean; comparable: boolean;
  before: Totals; after: Totals; netDifference: string; lines: LineAnswer[]; problems: { key: string; subject: string | null }[]; steps: { component: string | null; step: string; text: string }[];
}
export interface ChangeDescription { index: number; kind: WhatIfKind; percent?: string; from?: string; components?: string[] | null; remove?: number; add?: number; template?: string | null; code?: string; component?: string; policyType?: string; lines?: number }
export interface WhatIfAnswer {
  runId: string; runNo: string; kind: string; currencyCode: string; periodStart: string; periodEnd: string; engineVersion: string;
  explanation: { changes: ChangeDescription[]; notes: string[] };
  summary: { employees: number; changed: number; incomplete: number; hypothetical: number; removed: number; before: Totals; after: Totals; difference: Totals };
  components: LineAnswer[]; people: PersonAnswer[]; truncated: boolean;
}

export const whatIfApi = {
  /** Works the change set out over a run's stored snapshots; the run, or the period's regular run. Writes nothing. */
  simulate: (runId: string, changes: WhatIfChange[]) => requestJson<WhatIfAnswer>('POST', '/api/hrm/pay/whatif', { body: { runId, changes } }),
};
