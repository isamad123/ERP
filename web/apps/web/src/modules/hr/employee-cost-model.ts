// The cost split of a job (gap lines A2 and B15; FR-HRM-EMP-02, R-3838): shares in percent, each of a department or of a cost centre named in words (there is no list of cost centres until Finance, D-43).
// The server keeps fractions of 1 and checks the sum; the page only turns digits into the request and back, always as text, never through a float. Pure, so it is unit-tested.
import { decimalText } from '../payroll/salary-model';

export interface Share { kind: 'department' | 'centre'; department: string; centre: string; percent: string }
export const emptyShare = (): Share => ({ kind: 'department', department: '', centre: '', percent: '' });

export interface CostShare { department?: string; costCenterRef?: string; percent: string }

export type ShareProblem = 'emp.error.share' | 'emp.error.sharePercent';

/** What is wrong with a share before anything is sent, or null. The sum of the shares is the server's to check. */
export function shareProblem(s: Share): ShareProblem | null {
  if (s.kind === 'department' ? s.department === '' : s.centre.trim() === '') return 'emp.error.share';
  return decimalText(s.percent) === null ? 'emp.error.sharePercent' : null;
}

export const toCostAllocation = (shares: readonly Share[]): CostShare[] | undefined => (shares.length === 0 ? undefined : shares.map((s) => ({
  ...(s.kind === 'department' ? { department: s.department } : { costCenterRef: s.centre.trim() }), percent: decimalText(s.percent) ?? s.percent.trim(),
})));

/** `0.25` as `25`, by moving the point in the text. */
export function percentOf(fraction: unknown): string {
  const m = /^(\d+)(?:\.(\d+))?$/.exec(String(fraction ?? '').trim());
  if (!m) return '';
  const rest = (m[2] ?? '').padEnd(2, '0');
  const whole = `${m[1] ?? ''}${rest.slice(0, 2)}`.replace(/^0+(?=\d)/, '');
  const part = rest.slice(2).replace(/0+$/, '');
  return part ? `${whole}.${part}` : whole;
}

interface Stored { department?: unknown; cost_center_ref?: unknown; costCenterRef?: unknown; pct?: unknown }

/** The shares as the server keeps them (`pct` a fraction of 1). */
export function sharesFromStored(stored: unknown): Share[] {
  if (!Array.isArray(stored)) return [];
  return (stored as Stored[]).map((s) => {
    const centre = String(s.cost_center_ref ?? s.costCenterRef ?? '');
    return { ...emptyShare(), kind: centre ? 'centre' as const : 'department' as const, centre, department: String(s.department ?? ''), percent: percentOf(s.pct) };
  });
}
