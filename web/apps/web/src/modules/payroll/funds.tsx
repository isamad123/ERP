// The company funds screen (slice S1.54 part d, gap G10; FR-HRM-PAY-20, -21, FR-XM-32, D-43): the years of each fund with their base, status and liability, a new base with its proof, the
// second person's approval, working a year out again, the lock that raises the accounting event, the reversal, the shares by region, the eligible-worker list and the payable report.
// Every rule and figure is the server's (who may approve, the rate, the threshold, the shares, the distribution); this screen shows what it answered, in the server's words when it refuses.
import { useMemo, useRef, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { Banner, Button, DateField, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, Tabs, TextField, useToast } from '@erp/ui';
import { formatDate, formatMoney, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, lost, unclear } from '../../api/client';
import { PROOF_ACCEPT, PROOF_OWNER, proofFilesApi } from '../../api/attendance-requests';
import { fundsApi, type FundDetail, type FundYear } from '../../api/funds';
import { decimalText } from './salary-model';
import { companyName, useShell } from '../../shell/context';
import './funds-messages';
import './runs.css';

const KEY = ['hrm', 'company-funds'];

/** Money and dates through the formatters (exact decimal strings, never worked out here). */
export function useFundShown() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return {
    money: (value: string | null | undefined, currency: string | null | undefined) => (value === null || value === undefined ? '' : currency ? formatMoney(value, currency, lang, numbers) : value),
    day: (value: string | null | undefined) => (value ? formatDate(`${value.slice(0, 10)}T12:00:00Z`, lang, timeZone, numbers) : ''),
  };
}

/** A refusal in the server's words when this screen has a text for its key, else the plain refusal. */
export function useServerWords(prefix: 'fund' | 'tel') {
  const { t, server } = useText();
  return (e: unknown): string => {
    if (unclear(e)) return t('fund.unsure');
    const key = e instanceof ApiProblem ? e.key : '';
    const text = key ? `${prefix}.err.${key}` : '';
    const known = text ? t(text as MessageKey) : '';
    return known && known !== text ? known : (e instanceof ApiProblem ? server(Object.values(e.fieldErrors)[0]?.[0] ?? key) : null) ?? t(`${prefix}.err.other` as MessageKey);
  };
}

export default function CompanyFundsScreen() {
  const { t } = useText();
  const { me, can, activeCompany } = useShell();
  const { locale } = useLocaleSettings();
  const readable = useMemo(() => me.companies.filter((c) => can('hrm.company_contributions.read', c.id)), [me.companies, can]);
  const [picked, setPicked] = useState<string | null>(null);
  const companyId = picked ?? readable.find((c) => c.id === activeCompany?.id)?.id ?? readable.find((c) => c.id === me.defaultCompanyId)?.id ?? readable[0]?.id ?? null;
  if (!companyId) return <div className="erp-page"><PageHeader title={t('fund.title')} /><ErrorPanel level={1} message={t('fund.denied')} /></div>;
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('fund.title')} description={t('fund.description')} />
      {readable.length > 1 && <SelectField label={t('fund.company')} options={readable.map((c) => ({ id: c.id, label: companyName(c, locale), detail: c.code }))} value={companyId} onChange={setPicked} />}
      <Tabs label={t('fund.tabs')} tabs={[
        { id: 'years', title: t('fund.tab.years'), content: <Years companyId={companyId} /> },
        { id: 'payable', title: t('fund.tab.payable'), content: <Payable companyId={companyId} /> },
      ]} />
    </div>
  );
}

function Failed({ error, retry }: { error: unknown; retry: () => unknown }) {
  const { t } = useText();
  const denied = error instanceof ApiProblem && error.status === 403;
  return <ErrorPanel message={denied ? t('fund.denied') : t('fund.error')} reference={error instanceof ApiProblem ? error.reference : null}
    action={denied ? undefined : <Button variant="secondary" onPress={() => { void retry(); }}>{t('fund.retry')}</Button>} />;
}

function Years({ companyId }: { companyId: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const shown = useFundShown();
  const [open, setOpen] = useState<string | null>(null);
  const years = useQuery({ queryKey: [...KEY, 'list', companyId], queryFn: ({ signal }) => fundsApi.list(companyId, signal) });
  return (
    <div className="erp-stack">
      {writable && can('hrm.company_contributions.manage', companyId) && <div><BaseDialog companyId={companyId} /></div>}
      {years.isPending ? <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('fund.loading')}</span></>
        : years.isError ? <Failed error={years.error} retry={years.refetch} />
        : years.data.items.length === 0 ? <EmptyState title={t('fund.empty')} />
        : (
          <ScrollRegion label={t('fund.years')}>
            <table className="erp-table erp-run-table">
              <caption className="erp-visually-hidden">{t('fund.years')}</caption>
              <thead><tr><th scope="col">{t('fund.col.fund')}</th><th scope="col">{t('fund.col.year')}</th><th scope="col">{t('fund.col.base')}</th><th scope="col">{t('fund.col.status')}</th><th scope="col">{t('fund.col.liability')}</th><th scope="col"><span className="erp-visually-hidden">{t('fund.col.actions')}</span></th></tr></thead>
              <tbody>
                {years.data.items.map((y) => (
                  <tr key={y.id}>
                    <th scope="row">{y.fundCode}</th>
                    <td>{shown.day(y.periodStart)} – {shown.day(y.periodEnd)}</td>
                    <td>{shown.money(y.baseAmount, y.currencyCode)}</td>
                    <td>{t(`fund.status.${y.status}` as MessageKey)}</td>
                    <td>{shown.money(y.liability, y.currencyCode)}</td>
                    <td><Button variant="secondary" onPress={() => setOpen(y.id)}>{t('fund.open', { fund: y.fundCode })}</Button></td>
                  </tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
        )}
      {open && <Detail id={open} companyId={companyId} />}
    </div>
  );
}

/** A year's base, or the correction of one while it is a draft (S1.97): the correction sends the whole entry as the form shows it, with the version read, and whoever corrects it is its new maker. */
function BaseDialog({ companyId, year }: { companyId: string; year?: FundYear }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const words = useServerWords('fund');
  const input = useRef<HTMLInputElement>(null);
  const [fund, setFund] = useState(year?.fundCode ?? '');
  const [start, setStart] = useState<CalendarDate | null>(year ? parseDate(year.periodStart) : null);
  const [end, setEnd] = useState<CalendarDate | null>(year ? parseDate(year.periodEnd) : null);
  const [kind, setKind] = useState(year?.baseKind ?? '');
  const [amount, setAmount] = useState(year?.baseAmount ?? '');
  const [currency, setCurrency] = useState(year?.currencyCode ?? '');
  const [source, setSource] = useState(year?.baseSource ?? '');
  const [files, setFiles] = useState<string[]>(year?.fileIds ?? []);
  const [problem, setProblem] = useState<string | null>(null);
  const create = useMutation({
    mutationFn: () => {
      const input = { companyId, fundCode: fund.trim(), periodStart: start?.toString() ?? '', periodEnd: end?.toString() ?? '', baseKind: kind.trim(), baseAmount: decimalText(amount) ?? amount.trim(),
        currencyCode: currency.trim().toUpperCase(), baseSource: source.trim(), fileIds: files };
      return year ? fundsApi.change(year.id, { ...input, rowVersion: year.rowVersion }) : fundsApi.create(input);
    },
    onSuccess: async () => { setProblem(null); toast.success(t(year ? 'fund.edit.done' : 'fund.created')); await queryClient.invalidateQueries({ queryKey: KEY }); },
    onError: (e) => {
      setProblem(words(e));
      if (!unclear(e)) return;
      toast.error(words(e)); // when the entry turns out to be changed, this form goes with its old version: the message stays
      void queryClient.invalidateQueries({ queryKey: KEY });
    },
  });
  const upload = async (list: FileList | null) => {
    const ids: string[] = [];
    for (const file of Array.from(list ?? [])) {
      try { ids.push((await proofFilesApi.upload(PROOF_OWNER.companyFund, companyId, file)).id); } catch (e) { setProblem(words(e)); }
    }
    setFiles((now) => [...now, ...ids]);
  };
  return (
    <Dialog title={t(year ? 'fund.edit' : 'fund.new')} trigger={<Button variant={year ? 'secondary' : 'primary'}>{t(year ? 'fund.edit' : 'fund.new')}</Button>}
      actions={(close) => (
        <>
          <Button variant="secondary" onPress={close}>{t('fund.cancel')}</Button>
          <Button variant="primary" isPending={create.isPending} isDisabled={!fund.trim() || !start || !end || !kind.trim() || !amount.trim() || !currency.trim() || !source.trim() || files.length === 0}
            onPress={() => create.mutate(undefined, { onSuccess: close })}>{t('fund.save')}</Button>
        </>
      )}>
      {year && <p className="erp-muted">{t('fund.edit.help')}</p>}
      <TextField label={t('fund.fundCode')} value={fund} onChange={setFund} isRequired />
      <DateField label={t('fund.start')} isRequired value={start} onChange={(v) => setStart(v ? parseDate(v.toString()) : null)} />
      <DateField label={t('fund.end')} isRequired value={end} onChange={(v) => setEnd(v ? parseDate(v.toString()) : null)} />
      <TextField label={t('fund.baseKind')} value={kind} onChange={setKind} isRequired />
      <TextField label={t('fund.baseAmount')} inputMode="text" value={amount} onChange={setAmount} isRequired />
      <TextField label={t('fund.currency')} value={currency} onChange={setCurrency} isRequired />
      <TextField label={t('fund.source')} value={source} onChange={setSource} isRequired />
      <div className="erp-row">
        <Button variant="secondary" onPress={() => input.current?.click()}>{t('fund.proof')}</Button>
        <span className="erp-muted">{t('fund.proofCount', { count: files.length })}</span>
        <input ref={input} type="file" multiple accept={PROOF_ACCEPT} hidden aria-hidden="true" tabIndex={-1} data-testid="fund-proof-input" onChange={(e) => { void upload(e.target.files); }} />
      </div>
      {problem && <Banner tone="danger">{problem}</Banner>}
    </Dialog>
  );
}

function Detail({ id, companyId }: { id: string; companyId: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const toast = useToast();
  const queryClient = useQueryClient();
  const words = useServerWords('fund');
  const shown = useFundShown();
  const [problem, setProblem] = useState<string | null>(null);
  const [reason, setReason] = useState('');
  const detail = useQuery({ queryKey: [...KEY, 'detail', id], queryFn: ({ signal }) => fundsApi.get(id, signal) });
  const act = useMutation({
    mutationFn: (action: 'approve' | 'recalculate' | 'return' | 'lock' | 'reverse' | 'cancel') => fundsApi.act(id, action, action === 'reverse' || action === 'cancel' || action === 'return' ? reason.trim() : undefined),
    onSuccess: async () => { setProblem(null); toast.success(t('fund.done')); await queryClient.invalidateQueries({ queryKey: KEY }); },
    onError: (e) => { setProblem(words(e)); if (unclear(e)) void queryClient.invalidateQueries({ queryKey: KEY }); },
  });
  if (detail.isPending) return <Skeleton lines={4} />;
  if (detail.data === undefined || lost(detail)) return <Failed error={detail.error} retry={detail.refetch} />;
  const d: FundDetail = detail.data;
  const y: FundYear = d.row;
  const approve = writable && can('hrm.company_contributions.approve', companyId);
  const manage = writable && can('hrm.company_contributions.manage', companyId);
  return (
    <section className="erp-stack" aria-label={t('fund.detail')}>
      <h2>{y.fundCode} · {shown.day(y.periodStart)} – {shown.day(y.periodEnd)} · {t(`fund.status.${y.status}` as MessageKey)}</h2>
      <p>{t('fund.col.base')}: {shown.money(y.baseAmount, y.currencyCode)} ({y.baseKind}; {y.baseSource})</p>
      {y.liability !== null && <p>{t('fund.col.liability')}: {shown.money(y.liability, y.currencyCode)}</p>}
      <div className="erp-row">
        {y.status === 'draft' && manage && <BaseDialog key={y.rowVersion} companyId={companyId} year={y} />}
        {y.status === 'draft' && approve && <Button variant="primary" isPending={act.isPending} onPress={() => act.mutate('approve')}>{t('fund.act.approve')}</Button>}
        {y.status === 'approved' && approve && <Button variant="secondary" isPending={act.isPending} onPress={() => act.mutate('recalculate')}>{t('fund.act.recalculate')}</Button>}
        {y.status === 'approved' && (approve || manage) && <Button variant="secondary" isPending={act.isPending} onPress={() => act.mutate('return')}>{t('fund.act.return')}</Button>}
        {y.status === 'approved' && approve && <Button variant="primary" isPending={act.isPending} onPress={() => act.mutate('lock')}>{t('fund.act.lock')}</Button>}
        {(y.status === 'draft' || y.status === 'approved') && manage && <Button variant="secondary" isPending={act.isPending} onPress={() => act.mutate('cancel')}>{t('fund.act.cancel')}</Button>}
      </div>
      {y.status === 'locked' && approve && (
        <div className="erp-row">
          <TextField label={t('fund.reverseReason')} value={reason} onChange={setReason} />
          <Button variant="secondary" isDisabled={!reason.trim()} isPending={act.isPending} onPress={() => act.mutate('reverse')}>{t('fund.act.reverse')}</Button>
        </div>
      )}
      {detail.isError && <Banner tone="warning">{t('fund.stale')}</Banner>}
      {problem && <Banner tone="danger">{problem}</Banner>}
      {d.shares.length === 0 ? <p className="erp-muted">{t('fund.noShares')}</p> : (
        <ScrollRegion label={t('fund.shares')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('fund.shares')}</caption>
            <thead><tr><th scope="col">{t('fund.col.region')}</th><th scope="col">{t('fund.col.share')}</th><th scope="col">{t('fund.col.amount')}</th></tr></thead>
            <tbody>{d.shares.map((s) => <tr key={s.region}><th scope="row">{s.region}</th><td>{s.share}</td><td>{shown.money(s.amount, y.currencyCode)}</td></tr>)}</tbody>
          </table>
        </ScrollRegion>
      )}
      {d.steps.length > 0 && (
        <details>
          <summary>{t('fund.steps')}</summary>
          <ol>{d.steps.map((s, i) => <li key={i} dir="ltr">{s}</li>)}</ol>
        </details>
      )}
      {y.status !== 'draft' && y.status !== 'cancelled' && can('hrm.company_contribution_workers.read', companyId) && <Workers id={id} currency={y.currencyCode} />}
    </section>
  );
}

function Workers({ id, currency }: { id: string; currency: string }) {
  const { t } = useText();
  const shown = useFundShown();
  const workers = useQuery({ queryKey: [...KEY, 'workers', id], queryFn: ({ signal }) => fundsApi.workers(id, 1, signal) });
  if (workers.isPending) return <Skeleton lines={3} />;
  if (workers.isError) return <Failed error={workers.error} retry={workers.refetch} />;
  if (workers.data.items.length === 0) return null;
  return (
    <ScrollRegion label={t('fund.workers')}>
      <table className="erp-table erp-run-table">
        <caption className="erp-visually-hidden">{t('fund.workers')}</caption>
        <thead><tr><th scope="col">{t('fund.col.employee')}</th><th scope="col">{t('fund.col.region')}</th><th scope="col">{t('fund.col.days')}</th><th scope="col">{t('fund.col.eligible')}</th><th scope="col">{t('fund.col.wages')}</th><th scope="col">{t('fund.col.share')}</th></tr></thead>
        <tbody>
          {workers.data.items.map((w) => (
            <tr key={w.employmentId}>
              <th scope="row">{w.employeeNo ?? ''}</th>
              <td>{w.region ?? ''}</td>
              <td>{w.serviceDays}</td>
              <td>{w.eligible ? t('fund.yes') : `${t('fund.no')} · ${t(`fund.reason.${w.reason ?? 'rule'}` as MessageKey)}`}</td>
              <td>{w.wages === null ? t('fund.hidden') : shown.money(w.wages, currency)}</td>
              <td>{w.share === null ? (w.eligible ? t('fund.hidden') : '') : shown.money(w.share, currency)}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </ScrollRegion>
  );
}

function Payable({ companyId }: { companyId: string }) {
  const { t } = useText();
  const shown = useFundShown();
  const payable = useQuery({ queryKey: [...KEY, 'payable', companyId], queryFn: ({ signal }) => fundsApi.payable(companyId, signal) });
  if (payable.isPending) return <Skeleton lines={4} />;
  if (payable.isError) return <Failed error={payable.error} retry={payable.refetch} />;
  if (payable.data.items.length === 0) return <EmptyState title={t('fund.payableEmpty')} />;
  return (
    <ScrollRegion label={t('fund.payable')}>
      <table className="erp-table erp-run-table">
        <caption className="erp-visually-hidden">{t('fund.payable')}</caption>
        <thead><tr><th scope="col">{t('fund.col.fund')}</th><th scope="col">{t('fund.col.year')}</th><th scope="col">{t('fund.col.status')}</th><th scope="col">{t('fund.col.region')}</th><th scope="col">{t('fund.col.amount')}</th></tr></thead>
        <tbody>
          {payable.data.items.map((p) => (
            <tr key={`${p.id}-${p.region ?? ''}`}>
              <th scope="row">{p.fundCode}</th>
              <td>{shown.day(p.periodStart)} – {shown.day(p.periodEnd)}</td>
              <td>{t(`fund.status.${p.status}` as MessageKey)}</td>
              <td>{p.region ?? ''}</td>
              <td>{shown.money(p.amount, p.currencyCode)}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </ScrollRegion>
  );
}
