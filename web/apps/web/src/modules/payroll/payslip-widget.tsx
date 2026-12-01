// The home tile of the employee's payslips (slice S1.40b; FR-HRM-SSP-01): how many new payslips there are and a link to the page. A person with no payslips sees a plain link.
import { useQuery } from '@tanstack/react-query';
import { Receipt } from 'lucide-react';
import { Link } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { payslipsApi } from '../../api/payslips';
import { MY_PAYSLIPS_PATH } from './payslips-support';
import './payslips-messages';

export function MyPayslipsWidget() {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const slips = useQuery({ queryKey: ['hrm', 'my-payslips', 'list'], queryFn: ({ signal }) => payslipsApi.mine(signal), retry: false });
  if (!slips.data) return null; // loading, or a person who may not read payslips, sees no tile
  const fresh = slips.data.items.filter((s) => !s.readAt).length;
  return (
    <li className="erp-tile">
      <Receipt size={24} aria-hidden="true" />
      <h2>{fresh > 0 ? t('psl.widget.new', { count: formatInteger(fresh, numbers), n: fresh }) : t('psl.widget.none')}</h2>
      <Link href={MY_PAYSLIPS_PATH}>{t('psl.widget.open')}</Link>
    </li>
  );
}
