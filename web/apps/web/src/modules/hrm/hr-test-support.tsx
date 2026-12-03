// Shared set-up of the S1.51b screen tests: the dashboard and report fixtures, and a render at an address (a count's link arrives with its filters in the address).
import { render } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import { ShellValueProvider, type ShellValue } from '../../shell/context';
import type { HrDashboard } from '../../api/hr-reports';
import { COMPANY, UNIT } from './live-test-support';

export { COMPANY, UNIT, json, orgAnswer, sent, serve, shell } from './live-test-support';

export function showAt(path: string, element: React.ReactNode, value: ShellValue, locale: 'en' | 'ur' = 'en') {
  return render(
    <MemoryRouter initialEntries={[path]}>
      <I18nRoot locale={locale}>
        <ToastProvider>
          <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
            <ShellValueProvider value={value}>{element}</ShellValueProvider>
          </QueryClientProvider>
        </ToastProvider>
      </I18nRoot>
    </MemoryRouter>,
  );
}

const drill = (code: string, query: Record<string, string | number> = {}) => ({ code, query: { companyId: COMPANY, ...query } });

export const DASH: HrDashboard = {
  asOf: '2026-11-25', from: '2025-11-26', to: '2026-11-25', today: '2026-11-25', days: 60,
  tiles: {
    headcount: {
      total: 42, drill: drill('employee_master', { asOf: '2026-11-25' }),
      byUnit: { groups: [{ id: UNIT, name: 'Operations', count: 30, drill: drill('employee_master', { asOf: '2026-11-25', unitId: UNIT }) }, { id: null, name: null, count: 12, drill: null }], total: 42 },
      byGrade: { groups: [{ id: 'g1', code: 'G1', name: 'Grade one', count: 42, drill: drill('employee_master', { asOf: '2026-11-25', gradeId: 'g1' }) }], total: 42 },
    },
    movements: {
      months: [
        { month: '2026-10', from: '2026-10-01', to: '2026-10-31', joiners: 3, exits: 1, joinersDrill: drill('movements', { from: '2026-10-01', to: '2026-10-31', kind: 'joiner' }), exitsDrill: drill('movements', { from: '2026-10-01', to: '2026-10-31', kind: 'exit' }) },
        { month: '2026-11', from: '2026-11-01', to: '2026-11-25', joiners: 2, exits: 0, joinersDrill: drill('movements', { from: '2026-11-01', to: '2026-11-25', kind: 'joiner' }), exitsDrill: drill('movements', { from: '2026-11-01', to: '2026-11-25', kind: 'exit' }) },
      ],
      joiners: 5, exits: 1,
    },
    demographics: {
      total: 42, gender: { male: 25, female: 16, other: 1, maleDrill: drill('employee_master', { gender: 'male' }), femaleDrill: drill('employee_master', { gender: 'female' }) },
      ageAvailable: true, ageBands: [{ from: null, to: 29, count: 10, drill: drill('employee_master', { ageTo: 29 }) }, { from: 30, to: 39, count: 20, drill: drill('employee_master', { ageFrom: 30, ageTo: 39 }) }, { from: 40, to: null, count: 12, drill: drill('employee_master', { ageFrom: 40 }) }],
      unknownAge: 0,
    },
    attrition: {
      leavers: 6, opening: 36, closing: 42, average: '39.0', ratePercent: '15.38', formula: 'leavers / ((opening + closing) / 2)', openingAsOf: '2025-11-25', closingAsOf: '2026-11-25',
      leaversDrill: drill('movements', { from: '2025-11-26', to: '2026-11-25', kind: 'exit' }), openingDrill: drill('employee_master', { asOf: '2025-11-25' }), closingDrill: drill('employee_master', { asOf: '2026-11-25' }),
    },
    leaveLiability: { available: true, leaveYear: 2026, byType: [{ code: 'ANNUAL', unit: 'day', people: 30, balance: '412.5' }, { code: 'SICK', unit: 'hour', people: 10, balance: '80' }], valuation: { tooLarge: false, people: 40, valued: 30, notPayable: 6, cannotValue: 4, amountsShown: true, totals: [{ currencyCode: 'PKR', amount: '1250000' }] }, valuationDrill: drill('leave_liability', { leaveYear: 2026 }), drill: drill('balance_summary', { leaveYear: 2026 }) },
    expiries: {
      days: 60, contractEnd: 4, probationEnd: 3, total: 7, drill: drill('expiries', { days: 60 }), contractDrill: drill('expiries', { days: 60, kind: 'contract_end' }), probationDrill: drill('expiries', { days: 60, kind: 'probation_end' }),
      next: [{ employmentId: 'e1', employeeNo: 'E-7', firstName: 'Amna', lastName: 'Khan', kind: 'contract_end', endDate: '2026-12-05', daysToEnd: 10, unitName: 'Operations' }],
    },
  },
};

export const CATALOGUE = {
  entries: [
    { code: 'hr.employee_master', module: 'hrm', kind: 'report', nameKey: 'reports.hr.employee_master.name', descriptionKey: 'reports.hr.employee_master.description', permission: 'hrm.reports.hr.read', api: '/api/hrm/hr-reports/employee_master', filters: ['companyId', 'asOf', 'unitId', 'branchId', 'locationId', 'gradeId', 'status', 'kind', 'search', 'gender', 'ageFrom', 'ageTo'], exportType: 'hrm.rpt_hr_employee_master', columns: ['employmentId', 'employeeNo', 'firstName', 'lastName', 'gender', 'dateOfBirth', 'joiningDate', 'orgUnitId', 'gradeId', 'unitName', 'locationName'], needs: null },
    { code: 'hr.strength', module: 'hrm', kind: 'report', nameKey: 'reports.hr.strength.name', descriptionKey: 'reports.hr.strength.description', permission: 'hrm.reports.hr.read', api: '/api/hrm/hr-reports/strength', filters: ['companyId', 'asOf', 'groupBy', 'unitId'], exportType: 'hrm.rpt_hr_strength', columns: ['groupBy', 'groupId', 'name', 'headcount', 'male', 'female', 'other'], needs: null },
    { code: 'hr.movements', module: 'hrm', kind: 'report', nameKey: 'reports.hr.movements.name', descriptionKey: 'reports.hr.movements.description', permission: 'hrm.reports.hr.read', api: '/api/hrm/hr-reports/movements', filters: ['companyId', 'from', 'to', 'unitId', 'kind', 'search'], exportType: 'hrm.rpt_hr_movements', columns: ['employeeNo', 'kind', 'effectiveDate', 'unitName'], needs: null },
    { code: 'hr.expiries', module: 'hrm', kind: 'report', nameKey: 'reports.hr.expiries.name', descriptionKey: 'reports.hr.expiries.description', permission: 'hrm.reports.hr.read', api: '/api/hrm/hr-reports/expiries', filters: ['companyId', 'days', 'from', 'to', 'kind'], exportType: 'hrm.rpt_hr_expiries', columns: ['employeeNo', 'kind', 'endDate', 'daysToEnd'], needs: null },
    { code: 'leave.balance_summary', module: 'hrm', kind: 'report', nameKey: 'reports.hr.leave_balance.name', descriptionKey: 'reports.hr.leave_balance.description', permission: 'hrm.leave_reports.read', api: '/api/hrm/leave/reports/balance_summary', filters: [], exportType: 'hrm.rpt_leave_balance_summary', columns: null, needs: null },
    { code: 'att.muster_daily', module: 'hrm', kind: 'report', nameKey: 'reports.hr.att_muster_daily.name', descriptionKey: 'reports.hr.att_muster_daily.description', permission: 'hrm.attendance_reports.read', api: '/api/hrm/attendance/reports/muster_daily', filters: [], exportType: 'hrm.rpt_att_muster_daily', columns: null, needs: null },
    { code: 'pay.register', module: 'hrm', kind: 'report', nameKey: 'reports.hr.pay_register.name', descriptionKey: 'reports.hr.pay_register.description', permission: 'hrm.pay_reports.read', api: '/api/hrm/payroll-reports/register', filters: [], exportType: 'hrm.rpt_pay_register', columns: null, needs: 'runId' },
    { code: 'hr.tile.headcount', module: 'hrm', kind: 'tile', nameKey: 'reports.hr.tile.headcount.name', descriptionKey: 'reports.hr.tile.headcount.description', permission: 'hrm.reports.hr.read', api: '/api/hrm/hr-dashboard', filters: [], exportType: '', columns: null, needs: null },
  ],
};
