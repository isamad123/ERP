// My tax certificates (slice S1.46b Build item 6; FR-HRM-CPL-05, FR-HRM-SSP-01, GHR-06): the employee's own annual tax statements and certificates, newest tax year first, a "provisional" mark for a year
// not closed yet, and the PDF as stored (English and Urdu are in the document). The server shows only the signed-in person's own; nothing about anybody else is reachable from here.
import { useMutation, useQuery } from '@tanstack/react-query';
import { Button, ScrollRegion, Skeleton, StatusChip, useToast } from '@erp/ui';
import { formatInteger, formatMoney, useText } from '@erp/i18n';
import { returnsApi, type TaxCertificate } from '../../api/returns';
import { useDateText, useRefusal } from './compliance-common';
import { saveFile } from './payslips-support';
import './compliance-messages';

export function MyCertificates() {
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const text = useDateText();
  const list = useQuery({ queryKey: ['hrm', 'my-tax-certificates'], queryFn: ({ signal }) => returnsApi.mine(signal), retry: false });
  const download = useMutation({
    mutationFn: async (x: TaxCertificate) => saveFile(await returnsApi.certificateFile(x.id), `tax-certificate-${x.taxYear}.pdf`),
    onSuccess: () => toast.success(t('cpl.ret.downloaded')),
    onError: (e) => toast.error(refusal(e)),
  });
  if (list.isPending) return <Skeleton lines={2} />;
  if (list.isError || !list.data || list.data.length === 0) return null; // nothing to show (or not allowed): the page keeps its other sections
  return (
    <div className="erp-stack">
      <h2 className="erp-h3">{t('cpl.mycert.title')}</h2>
      <ScrollRegion label={t('cpl.mycert.title')}>
        <table className="erp-table erp-cpl-table">
          <caption className="erp-visually-hidden">{t('cpl.mycert.title')}</caption>
          <thead><tr>
            <th scope="col">{t('cpl.cert.col.year')}</th><th scope="col">{t('cpl.cert.col.taxable')}</th><th scope="col">{t('cpl.cert.col.tax')}</th><th scope="col">{t('cpl.cert.col.made')}</th><th scope="col">{t('cpl.col.actions')}</th>
          </tr></thead>
          <tbody>{list.data.map((x) => (
            <tr key={x.id}>
              <th scope="row">{formatInteger(x.taxYear, text.numbers).replace(/[,٬]/g, '')}{x.provisional ? <> <StatusChip status="pending" label={t('cpl.cert.provisional')} /></> : null}</th>
              <td>{x.figures ? <bdi>{formatMoney(x.figures.taxableIncome, x.figures.currency, text.lang, text.numbers)}</bdi> : '—'}</td>
              <td>{x.figures ? <bdi>{formatMoney(x.figures.taxDeducted, x.figures.currency, text.lang, text.numbers)}</bdi> : '—'}</td>
              <td>{text.date(x.createdAt.slice(0, 10))}</td>
              <td><Button variant="quiet" isDisabled={download.isPending} onPress={() => download.mutate(x)}>{t('cpl.ret.download')}</Button></td>
            </tr>))}
          </tbody>
        </table>
      </ScrollRegion>
    </div>
  );
}
