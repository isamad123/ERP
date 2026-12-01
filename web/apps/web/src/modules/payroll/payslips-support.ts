// Small shared pieces of the payslip and report screens (slice S1.40b; FR-HRM-PAY-28, FR-HRM-PAY-29, GHR-06): the text of a refusal in plain words and saving a downloaded file.
// Nothing is worked out here: every figure is the server's, shown through the exact-decimal formatter, and nothing is kept in browser storage.
import { useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';

export const MY_PAYSLIPS_PATH = '/me/payslips';
export const REPORTS_PATH = '/payroll/reports';
export const runPayslipsPath = (runId: string) => `/payroll/runs/${runId}/payslips`;
export const isDenied = (e: unknown) => e instanceof ApiProblem && (e.status === 403 || e.status === 404);

/** The text of a refused request: the server's text for its key, filled with the facts it sent, never the raw key. */
export function useRefusal() {
  const { t, server } = useText();
  return (error: unknown): string => {
    if (error instanceof ApiProblem) {
      if (error.status === 0) return t('psl.error');
      const facts = Object.fromEntries(Object.entries(error.extensions).filter(([, v]) => typeof v === 'string' || typeof v === 'number')) as Record<string, string | number>;
      return server(error.errors[0] ?? error.key, facts) ?? server(error.key, facts) ?? t('psl.error');
    }
    return t('psl.error');
  };
}

/** Hands a downloaded file to the browser's own save (an object address that is dropped at once). */
export function saveFile(blob: Blob, fileName: string): void {
  const url = URL.createObjectURL(blob);
  const link = document.createElement('a');
  link.href = url;
  link.download = fileName;
  document.body.appendChild(link);
  link.click();
  link.remove();
  URL.revokeObjectURL(url);
}
