// Client of the contracts of an employment (slice S1.95 item 2; FR-HRM-EMP-09): the generated client reads them, these two addresses record and renew one. The server numbers, checks and refuses.
import type { Contract } from '@erp/generated/api/hrm';
import { requestJson } from './client';

/** A field the reader's role may not see is not in the answer. */
export type ContractRow = Pick<Contract, 'id' | 'contractNo' | 'startDate' | 'status' | 'rowVersion'> & Partial<Pick<Contract, 'endDate' | 'renewalNoticeDays' | 'terms' | 'renewsContractId'>>;
export interface ContractBody { startDate?: string; endDate?: string; renewalNoticeDays?: number; terms?: Record<string, string>; rowVersion?: number }

/** What became of the employment's expected end date (gap part G3, R-3837). */
export interface ContractSaved { id: string; contractNo: string; expectedEnd?: 'recorded' | 'waiting' | 'not_recorded' | null }

export const contractsApi = {
  create: (employmentId: string, body: ContractBody) => requestJson<ContractSaved>('POST', `/api/hrm/employments/${encodeURIComponent(employmentId)}/contracts`, { body }),
  renew: (contractId: string, body: ContractBody) => requestJson<ContractSaved>('POST', `/api/hrm/contracts/${encodeURIComponent(contractId)}/renew`, { body }),
};
