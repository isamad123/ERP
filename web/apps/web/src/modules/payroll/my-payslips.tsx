// My payslips (slice S1.40b; FR-HRM-PAY-28, FR-HRM-SSP-01, GHR-06): the employee's own payslips, the PDF as stored and the password-protected copy, and the slip password when the company's rule lets
// the employee choose it. The server decides what is shown: other people's payslips are never reachable, a password is sent once and never read back.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, PageHeader, PasswordField, ScrollRegion, Skeleton, StatusChip, useToast } from '@erp/ui';
import { formatDate, formatInteger, formatMoney, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { payslipsApi, type MySlip, type PasswordStatus } from '../../api/payslips';
import { useShell } from '../../shell/context';
import './my-payslips.css';
import { isDenied, saveFile, useRefusal } from './payslips-support';
import './payslips-messages';

const KEY = ['hrm', 'my-payslips'];

export default function MyPayslipsPage() {
  const { t } = useText();
  const slips = useQuery({ queryKey: [...KEY, 'list'], queryFn: ({ signal }) => payslipsApi.mine(signal), retry: false });
  const password = useQuery({ queryKey: [...KEY, 'password'], queryFn: ({ signal }) => payslipsApi.password(signal), retry: false });
  useDocumentTitle(t('psl.title'));
  if (slips.isPending || password.isPending) return <div className="erp-page"><Skeleton lines={6} /><span className="erp-visually-hidden" role="status">{t('psl.loading')}</span></div>;
  const failure = slips.error ?? password.error;
  if (failure || !slips.data || !password.data) {
    if (!failure) return null;
    return (
      <div className="erp-page">
        <ErrorPanel level={1} message={isDenied(failure) ? t('psl.denied') : t('psl.error')} reference={failure instanceof ApiProblem ? failure.reference : null}
          action={isDenied(failure) ? undefined : <Button variant="secondary" onPress={() => { void slips.refetch(); void password.refetch(); }}>{t('psl.retry')}</Button>} />
      </div>
    );
  }
  return (
    <div className="erp-page">
      <PageHeader title={t('psl.heading')} />
      {!password.data.hasEmployment ? <Banner tone="info">{t('psl.pw.none')}</Banner> : <SlipList items={slips.data.items} password={password.data} />}
      {password.data.hasEmployment && <PasswordPanel status={password.data} />}
    </div>
  );
}

function SlipList({ items, password }: { items: MySlip[]; password: PasswordStatus }) {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const [problem, setProblem] = useState<string | null>(null);
  const day = (d: string) => formatDate(`${d.slice(0, 10)}T12:00:00Z`, lang, timeZone, numbers);
  const period = (s: MySlip) => t('psl.period', { year: formatInteger(s.taxYear, numbers).replace(/[,٬]/g, ''), no: formatInteger(s.periodNo, numbers) });
  const named = (s: MySlip) => (s.provisional ? `${period(s)} (${t('psl.early')})` : period(s));
  const download = useMutation({
    mutationFn: async ({ slip, protectedCopy }: { slip: MySlip; protectedCopy: boolean }) => {
      saveFile(await payslipsApi.file(slip.id, protectedCopy), `payslip-${slip.taxYear}-${String(slip.periodNo).padStart(2, '0')}${slip.provisional ? '-early' : ''}${protectedCopy ? '-protected' : ''}.pdf`);
    },
    onSuccess: async () => { setProblem(null); toast.success(t('psl.download.done')); await queryClient.invalidateQueries({ queryKey: KEY }); },
    onError: (e) => setProblem(refusal(e)),
  });
  const mayProtect = password.protectorAvailable;
  return (
    <section aria-label={t('psl.table')} className="erp-stack">
      {problem && <Banner tone="danger">{problem}</Banner>}
      {items[0] && (
        <div className="erp-slip-head">
          <p className="erp-slip-period">{period(items[0])}</p>
          {items[0].provisional && <StatusChip status="pending" label={t('psl.early')} />}
          <p className="erp-slip-label">{t('psl.col.net')}</p>
          <p className="erp-slip-net">{items[0].net == null ? <span aria-label={t('psl.hidden')}>—</span> : <bdi>{formatMoney(String(items[0].net), items[0].currencyCode, lang, numbers)}</bdi>}</p>
          <p className="erp-slip-paid">{t('psl.col.paid')}: {day(items[0].paymentDate)}</p>
        </div>
      )}
      {items.length === 0 ? <EmptyState title={t('psl.empty')} /> : (
        <ScrollRegion label={t('psl.table')}>
          <table className="erp-table erp-slip-table">
            <caption className="erp-visually-hidden">{t('psl.table')}</caption>
            <thead><tr>
              <th scope="col">{t('psl.col.period')}</th><th scope="col">{t('psl.col.paid')}</th><th scope="col">{t('psl.col.net')}</th><th scope="col">{t('psl.col.version')}</th>
              <th scope="col">{t('psl.col.status')}</th><th scope="col">{t('psl.col.actions')}</th>
            </tr></thead>
            <tbody>
              {items.map((s) => (
                <tr key={s.id}>
                  <th scope="row">{period(s)}{s.provisional && <><br /><span className="erp-muted">{t('psl.early')}</span></>}</th>
                  <td>{day(s.paymentDate)}</td>
                  <td>{s.net == null ? <span aria-label={t('psl.hidden')}>—</span> : <bdi>{formatMoney(String(s.net), s.currencyCode, lang, numbers)}</bdi>}</td>
                  <td>{formatInteger(s.version, numbers)}</td>
                  <td><StatusChip status={s.readAt ? 'inactive' : 'pending'} label={s.readAt ? t('psl.seen') : t('psl.new')} /></td>
                  <td>
                    <div className="erp-row erp-wrap">
                      <Button variant="secondary" aria-label={t('psl.download.aria', { period: named(s) })} isDisabled={download.isPending} onPress={() => download.mutate({ slip: s, protectedCopy: false })}>{t('psl.download')}</Button>
                      {mayProtect && <Button variant="secondary" aria-label={t('psl.protected.aria', { period: named(s) })} isDisabled={download.isPending} onPress={() => download.mutate({ slip: s, protectedCopy: true })}>{t('psl.protected')}</Button>}
                    </div>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
    </section>
  );
}

function PasswordPanel({ status }: { status: PasswordStatus }) {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const { writable } = useShell();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const [value, setValue] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const save = useMutation({
    mutationFn: () => payslipsApi.setPassword(value),
    onSuccess: async () => { setValue(''); setProblem(null); toast.success(t('psl.pw.saved')); await queryClient.invalidateQueries({ queryKey: [...KEY, 'password'] }); },
    onError: (e) => setProblem(refusal(e)),
  });
  const userSet = status.rule === 'user_set';
  return (
    <section aria-label={t('psl.pw.title')} className="erp-stack">
      <h2 className="erp-h3">{t('psl.pw.title')}</h2>
      <p>{userSet ? t('psl.pw.rule.user_set') : t('psl.pw.rule.id')}</p>
      {!status.protectorAvailable && <Banner tone="warning">{t('psl.pw.noprotector')}</Banner>}
      {userSet && (
        <>
          <p className="erp-muted">{status.isSet && status.setAt ? t('psl.pw.set', { when: formatDate(status.setAt, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) }) : t('psl.pw.unset')}</p>
          {writable && (
            <form className="erp-stack" onSubmit={(e) => { e.preventDefault(); save.mutate(); }}>
              {problem && <Banner tone="danger">{problem}</Banner>}
              <PasswordField label={t('psl.pw.field')} help={t('psl.pw.hint', { min: formatInteger(status.minLength, numbers) })} value={value} onChange={setValue} autoComplete="new-password" />
              <div className="erp-row"><Button type="submit" variant="primary" isDisabled={save.isPending || value.length === 0}>{t('psl.pw.save')}</Button></div>
            </form>
          )}
        </>
      )}
    </section>
  );
}
