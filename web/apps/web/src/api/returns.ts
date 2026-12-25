// Hand-written client of returns over locked pay runs and of tax certificates (slice S1.46b; FR-HRM-CPL-02, CPL-05, GHR-06). Every decision is the server's: who may make or read what, which employees
// are included, and whether figures are shown (they need the salary field class). A file is fetched as bytes and saved by the browser. No layout, rate or statutory value is held here.
import { problemOf, requestJson, send } from './client';

const enc = encodeURIComponent;
const qs = (params: Record<string, string | number | boolean | null | undefined>) => {
  const parts = Object.entries(params).filter(([, v]) => v !== null && v !== undefined && v !== '' && v !== false).map(([k, v]) => `${k}=${enc(String(v))}`);
  return parts.length > 0 ? `?${parts.join('&')}` : '';
};

export interface StatutoryReturn {
  id: string; companyId: string; kind: 'return'; returnCode: string; periodLabel: string; versionNo: number; sourceRunIds: string[]; complianceTaskId: string | null;
  templateCode: string | null; templateVersion: number | null; rowCount: number | null; reason: string | null; createdAt: string; createdBy: string; hasFile: boolean;
}
export interface CertificateFigures {
  gross: string; deductions: string; net: string; taxableIncome: string; taxDeducted: string; slabTaxableIncome: string; slabTax: string; separateTaxedIncome: string; separateTax: string;
  currency: string; periods: number; previousEmployerTaxableIncome: string; previousEmployerTaxDeducted: string;
}
export interface TaxCertificate {
  id: string; companyId: string; employmentId: string; employeeNo: string | null; employeeName: string; taxYear: number; versionNo: number; provisional: boolean; sourceRunIds: string[];
  templateCode: string | null; templateVersion: number | null; reason: string | null; createdAt: string; figures: CertificateFigures | null;
}
/** S1.83b: somebody no certificate is made for, with the server's reason (a text key); never an amount. */
export interface WithheldCertificate { employmentId: string; employeeNo: string | null; employeeName: string; reason: string }
export interface ReturnRequest { templateId: string; payRunIds: string[]; periodLabel: string; reason?: string }
export interface CertificateRequest { companyId: string; taxYear: number; employmentId?: string; regenerate?: boolean; reason?: string }

async function fileOf(path: string): Promise<Blob> {
  const response = await send('GET', path);
  if (!response.ok) throw await problemOf(response);
  return response.blob();
}

export const returnsApi = {
  list: async (filter: { companyId?: string; returnCode?: string; periodLabel?: string; includeSuperseded?: boolean }, signal?: AbortSignal): Promise<StatutoryReturn[]> =>
    (await requestJson<{ items: StatutoryReturn[] }>('GET', `/api/hrm/compliance/returns${qs({ ...filter, limit: 200 })}`, { signal })).items,
  generate: (body: ReturnRequest) => requestJson<StatutoryReturn>('POST', '/api/hrm/compliance/returns/generate', { body }),
  file: (id: string) => fileOf(`/api/hrm/compliance/returns/${enc(id)}/file`),
  certificates: (filter: { companyId?: string; taxYear?: number; includeSuperseded?: boolean }, signal?: AbortSignal): Promise<{ items: TaxCertificate[]; withheld?: WithheldCertificate[] }> =>
    requestJson('GET', `/api/hrm/tax-certificates${qs({ ...filter, limit: 500 })}`, { signal }),
  generateCertificates: (body: CertificateRequest) => requestJson<{ jobRunId: string }>('POST', '/api/hrm/tax-certificates/generate', { body }),
  mine: async (signal?: AbortSignal): Promise<TaxCertificate[]> => (await requestJson<{ items: TaxCertificate[] }>('GET', '/api/hrm/my/tax-certificates', { signal })).items,
  certificateFile: (id: string) => fileOf(`/api/hrm/tax-certificates/${enc(id)}/file`),
};
