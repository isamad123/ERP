// The decisions of payroll where a rule was overridden (gap part G7, B77, R-3766; FR-XM-32): the list of the audit page, for the runs and companies whose reports the reader may see.
import { useText } from '@erp/i18n';
import { payslipsApi } from '../../api/payslips';
import { ExceptionList } from '../admin/audit-exceptions';

export function PayrollExceptions() {
  const { t } = useText();
  return <ExceptionList name="payroll" read={payslipsApi.exceptions} intro={t('exc.payroll.intro')} />;
}
