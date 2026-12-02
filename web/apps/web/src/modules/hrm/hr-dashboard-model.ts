// Pure helpers of the HR dashboard and the HR reports (slice S1.51b): the address a count opens, the filters read from an address, and which columns a report shows.
import { parseDate, type CalendarDate } from '@internationalized/date';
import { HR_REPORT_CODES, hrQuery, type Drill, type HrFilter } from '../../api/hr-reports';

export const RUNNER = '/people/reports';
export const ISO_DAY = /^\d{4}-\d{2}-\d{2}$/;

/** The screen a drill opens: the report runner with the filters of the count, or nothing when the list belongs to a screen that reads no filters. */
export function drillHref(drill: Drill | null | undefined): string | null {
  if (!drill || !(HR_REPORT_CODES as readonly string[]).includes(drill.code)) return null;
  return `${RUNNER}/${drill.code}${hrQuery(drill.query)}`;
}

/** A date in the address or the answer as a calendar date, or null when it is not one. */
export function dayOf(value: string | null | undefined): CalendarDate | null {
  if (!value || !ISO_DAY.test(value)) return null;
  try { return parseDate(value); } catch { return null; }
}

export const FILTER_NAMES = ['companyId', 'asOf', 'from', 'to', 'days', 'unitId', 'branchId', 'locationId', 'gradeId', 'search', 'status', 'kind', 'groupBy', 'gender', 'ageFrom', 'ageTo'] as const;

/** The filters carried in the address (the dashboard's links arrive with them); only the names the server takes. */
export function filtersOf(params: URLSearchParams): HrFilter {
  const filter: Record<string, string> = {};
  for (const name of FILTER_NAMES) {
    const value = params.get(name);
    if (value) filter[name] = value;
  }
  return filter as HrFilter;
}

/** Whole days between 1 and 366 (the server's window), as typed; null when it is not one. */
export function validDays(text: string): number | null {
  if (!/^\d{1,3}$/.test(text.trim())) return null;
  const n = Number(text.trim());
  return n >= 1 && n <= 366 ? n : null;
}

/** A column that only carries an id (the name beside it is shown instead). */
export const isIdColumn = (name: string): boolean => /Id$/.test(name) || name === 'monthDay' || name === 'groupBy';
export const DATE_COLUMNS = new Set(['dateOfBirth', 'joiningDate', 'confirmationDate', 'expectedEndDate', 'separationDate', 'assignedFrom', 'assignedTo', 'effectiveDate', 'baseDate', 'nextDate', 'issueDate', 'expiryDate', 'endDate']);
export const COUNT_COLUMNS = new Set(['headcount', 'male', 'female', 'other', 'years', 'daysToExpiry', 'daysToEnd']);
/** Columns whose value is a code with a text of its own. */
export const CODE_COLUMNS = new Set(['gender', 'employeeType', 'status', 'kind', 'movement', 'reasonCode', 'documentType', 'groupBy']);

export const KNOWN_COLUMNS = new Set([
  'employeeNo', 'firstName', 'lastName', 'gender', 'dateOfBirth', 'employeeType', 'status', 'joiningDate', 'confirmationDate', 'expectedEndDate', 'separationDate', 'assignedFrom', 'assignedTo', 'title',
  'gradeCode', 'gradeName', 'unitName', 'branchName', 'locationName', 'groupBy', 'code', 'name', 'headcount', 'male', 'female', 'other', 'kind', 'reasonCode', 'effectiveDate', 'movement', 'baseDate', 'nextDate',
  'years', 'documentType', 'issueDate', 'expiryDate', 'daysToExpiry', 'endDate', 'daysToEnd',
]);

export const KNOWN_VALUES = new Set(['joiner', 'transfer', 'promotion', 'exit', 'other', 'contract_end', 'probation_end', 'birthday', 'work_anniversary', 'male', 'female', 'pre_joining', 'active', 'on_notice', 'separated',
  'cancelled', 'permanent', 'contract', 'probation', 'intern', 'daily_wage', 'consultant', 'part_time', 'unit', 'grade', 'location', 'branch']);
