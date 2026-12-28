// The company funds screen (slice S1.54 part d, gap G10; FR-HRM-PAY-20, -21, FR-XM-32, D-43): the years of each fund with their base, status and liability, a new base with its proof, the
// second person's approval, working a year out again, the lock that raises the accounting event, the reversal, the shares by region, the eligible-worker list and the payable report.
// Every rule and figure is the server's (who may approve, the rate, the threshold, the shares, the distribution); this screen shows what it answered, in the server's words when it refuses.
import { useMemo, useRef, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate } from '@internationalized/date';
import { Banner, Button, DateField, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, Tabs, TextField, useToast } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, lost, unclear } from '../../api/client';
import { PROOF_ACCEPT, PROOF_OWNER, proofFilesApi } from '../../api/attendance-requests';
import { fundsApi, type FundDetail, type FundYear } from '../../api/funds';
import { keepOr, Meanwhile, StaleNote, useAnswerWords, useChange } from '../../app/answer';
import { decimalText, exactMoney } from './salary-model';
import { companyName, useShell } from '../../shell/context';
import './funds-messages';
import './runs.css';

const KEY = ['hrm', 'company-funds'];

/** Money and dates through the formatters (exact decimal strings, never worked out here). */
export function useFundShown() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return {
    money: (value: string | null | undefined, currency: string | null | undefined) => (value === null || value === undefined ? '' : currency ? exactMoney(value, currency, lang, numbers) : value),
    day: (value: string | null | undefined) => (value ? formatDate(`${value.slice(0, 10)}T12:00:00Z`, lang, timeZone, numbers) : ''),
  };
}

/** A refusal in the server's words when this screen has a text for its key, else the plain refusal. */
export function useServerWords(prefix: 'fund' | 'tel') {
  const { t } = useText();
  return useAnswerWords(t(`${prefix}.err.other`), prefix);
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
  const [entering, setEntering] = useState(false);
  const years = useQuery({ queryKey: [...KEY, 'list', companyId], queryFn: ({ signal }) => fundsApi.list(companyId, signal) });
  return (
    <div className="erp-stack">
      {writable && can('hrm.company_contributions.manage', companyId) && <div><Button variant="primary" onPress={() => setEntering(true)}>{t('fund.new')}</Button></div>}
      {entering && <BaseDialog companyId={companyId} onClose={() => setEntering(false)} />}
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

/**
 * A year's base, or the correction of one while it is a draft (S1.97): the correction sends the whole entry with the version read last, and whoever corrects it is its new maker. What was not touched is sent as it stands
 * now, never as it stood when the form was filled (R-3087).
 */
function BaseDialog({ companyId, year, onClose }: { companyId: string; year?: FundYear; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const words = useServerWords('fund');
  const shown = useFundShown();
  const input = useRef<HTMLInputElement>(null);
  const at = (y?: FundYear) => ({ fund: y?.fundCode ?? '', start: y?.periodStart.slice(0, 10) ?? '', end: y?.periodEnd.slice(0, 10) ?? '', kind: y?.baseKind ?? '', amount: y?.baseAmount ?? '', currency: y?.currencyCode ?? '', source: y?.baseSource ?? '' });
  const now = at(year);
  const [was] = useState(now);
  const [v, setV] = useState(now);
  // The proof files as they stand now, less what was taken out here and with what was added here: a file somebody else added meanwhile stays (R-3096).
  const [wasFiles] = useState<readonly string[]>(year?.fileIds ?? []);
  const [added, setAdded] = useState<{ id: string; name: string }[]>([]);
  const [taken, setTaken] = useState<readonly string[]>([]);
  const nowFiles = year?.fileIds ?? [];
  const mine = (ids: readonly string[]): { id: string; name?: string }[] => [...ids.filter((id) => !taken.includes(id) && !added.some((a) => a.id === id)).map((id) => ({ id })), ...added];
  const files = mine(nowFiles);
  const [uploading, setUploading] = useState(false);
  const [notUploaded, setNotUploaded] = useState<string | null>(null);
  const reread = () => queryClient.invalidateQueries({ queryKey: KEY });
  const change = useChange(words, reread);
  // The names of the proof files already there; without the right to read them they are told apart by their number.
  const kept = useQuery({ queryKey: [...KEY, 'proof', year?.id], enabled: year !== undefined, gcTime: 0, retry: false, queryFn: () => proofFilesApi.list(PROOF_OWNER.companyFund, companyId) });
  const names = (list: { id: string; name?: string }[]) => list.map(nameOf).join(', ');
  const nameOf = (f: { id: string; name?: string }, i: number) => f.name ?? kept.data?.find((x) => x.id === f.id)?.fileName ?? t('fund.proofNo', { n: i + 1 });
  const set = (part: Partial<typeof v>) => setV((x) => ({ ...x, ...part }));
  const typed = { ...v, fund: v.fund.trim(), kind: v.kind.trim(), amount: decimalText(v.amount) ?? v.amount.trim(), currency: v.currency.trim().toUpperCase(), source: v.source.trim() };
  const body = () => ({
    companyId, fundCode: keepOr(was.fund, typed.fund, now.fund), periodStart: keepOr(was.start, typed.start, now.start), periodEnd: keepOr(was.end, typed.end, now.end), baseKind: keepOr(was.kind, typed.kind, now.kind),
    baseAmount: keepOr(was.amount, typed.amount, now.amount), currencyCode: keepOr(was.currency, typed.currency, now.currency), baseSource: keepOr(was.source, typed.source, now.source), fileIds: files.map((f) => f.id),
  });
  const save = () => change.run(() => (year ? fundsApi.change(year.id, { ...body(), rowVersion: year.rowVersion }) : fundsApi.create(body())),
    async () => { toast.success(t(year ? 'fund.edit.done' : 'fund.created')); onClose(); await reread(); });
  const upload = async (list: FileList | null) => {
    setUploading(true);
    setNotUploaded(null);
    for (const file of Array.from(list ?? [])) {
      try {
        const { id } = await proofFilesApi.upload(PROOF_OWNER.companyFund, companyId, file);
        setAdded((now) => [...now, { id, name: file.name }]);
      } catch (e) { setNotUploaded(unclear(e) ? t('fund.proofFailed', { file: file.name }) : words(e)); }
    }
    setUploading(false);
  };
  const day = (iso: string) => (iso ? parseDate(iso) : null);
  const iso = (d: { toString: () => string } | null) => (d ? d.toString() : '');
  return (
    <Dialog title={t(year ? 'fund.edit' : 'fund.new')} isOpen onOpenChange={(open) => { if (!open && !change.busy) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" isDisabled={change.busy} onPress={onClose}>{t('fund.cancel')}</Button>
          <Button variant="primary" isPending={change.busy} isDisabled={uploading || !typed.fund || !v.start || !v.end || !typed.kind || !typed.amount || !typed.currency || !typed.source || files.length === 0}
            onPress={() => { void save(); }}>{t('fund.save')}</Button>
        </>
      )}>
      {year && <p className="erp-muted">{t('fund.edit.help')}</p>}
      {year && <Meanwhile values={[[t('fund.fundCode'), was.fund, typed.fund, now.fund], [t('fund.start'), shown.day(was.start), shown.day(v.start), shown.day(now.start)], [t('fund.end'), shown.day(was.end), shown.day(v.end), shown.day(now.end)],
        [t('fund.baseKind'), was.kind, typed.kind, now.kind], [t('fund.baseAmount'), ...([was.amount, typed.amount, now.amount].map((x) => shown.money(x, now.currency)) as [string, string, string])], [t('fund.currency'), was.currency, typed.currency, now.currency], [t('fund.source'), was.source, typed.source, now.source],
        [t('fund.proofs'), names(wasFiles.map((id) => ({ id }))), names(mine(wasFiles)), names(nowFiles.map((id) => ({ id })))]]} />}
      <TextField label={t('fund.fundCode')} value={v.fund} onChange={(fund) => set({ fund })} isRequired />
      <DateField label={t('fund.start')} isRequired value={day(v.start)} onChange={(d) => set({ start: iso(d) })} />
      <DateField label={t('fund.end')} isRequired value={day(v.end)} onChange={(d) => set({ end: iso(d) })} />
      <TextField label={t('fund.baseKind')} value={v.kind} onChange={(kind) => set({ kind })} isRequired />
      <TextField label={t('fund.baseAmount')} inputMode="text" value={v.amount} onChange={(amount) => set({ amount })} isRequired />
      <TextField label={t('fund.currency')} value={v.currency} onChange={(currency) => set({ currency })} isRequired />
      <TextField label={t('fund.source')} value={v.source} onChange={(source) => set({ source })} isRequired />
      <div className="erp-row">
        <Button variant="secondary" isPending={uploading} onPress={() => input.current?.click()}>{t('fund.proof')}</Button>
        <span className="erp-muted">{t('fund.proofCount', { count: files.length })}</span>
        <input ref={input} type="file" multiple accept={PROOF_ACCEPT} hidden aria-hidden="true" tabIndex={-1} data-testid="fund-proof-input" onChange={(e) => { void upload(e.target.files); }} />
      </div>
      {files.length > 0 && <ul>{files.map((f, i) => <li key={f.id} className="erp-row"><bdi>{nameOf(f, i)}</bdi><Button variant="secondary" aria-label={t('fund.proofRemove', { file: nameOf(f, i) })} onPress={() => { setAdded((now) => now.filter((x) => x.id !== f.id)); setTaken((now) => [...now, f.id]); }}>{t('fund.proofRemove.short')}</Button></li>)}</ul>}
      {notUploaded && <Banner tone="danger">{notUploaded}</Banner>}
      {change.problem && <Banner tone="danger">{change.problem}</Banner>}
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
  const [editing, setEditing] = useState(false);
  const [reason, setReason] = useState('');
  const change = useChange(words, () => queryClient.invalidateQueries({ queryKey: KEY }));
  const detail = useQuery({ queryKey: [...KEY, 'detail', id], queryFn: ({ signal }) => fundsApi.get(id, signal) });
  const act = (action: 'approve' | 'recalculate' | 'return' | 'lock' | 'reverse' | 'cancel') => {
    void change.run(() => fundsApi.act(id, action, action === 'reverse' || action === 'cancel' || action === 'return' ? reason.trim() : undefined), async () => { toast.success(t('fund.done')); await queryClient.invalidateQueries({ queryKey: KEY }); });
  };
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
        {y.status === 'draft' && manage && <Button variant="secondary" onPress={() => setEditing(true)}>{t('fund.edit')}</Button>}
        {y.status === 'draft' && approve && <Button variant="primary" isPending={change.busy} onPress={() => act('approve')}>{t('fund.act.approve')}</Button>}
        {y.status === 'approved' && approve && <Button variant="secondary" isPending={change.busy} onPress={() => act('recalculate')}>{t('fund.act.recalculate')}</Button>}
        {y.status === 'approved' && (approve || manage) && <Button variant="secondary" isPending={change.busy} onPress={() => act('return')}>{t('fund.act.return')}</Button>}
        {y.status === 'approved' && approve && <Button variant="primary" isPending={change.busy} onPress={() => act('lock')}>{t('fund.act.lock')}</Button>}
        {(y.status === 'draft' || y.status === 'approved') && manage && <Button variant="secondary" isPending={change.busy} onPress={() => act('cancel')}>{t('fund.act.cancel')}</Button>}
      </div>
      {y.status === 'locked' && approve && (
        <div className="erp-row">
          <TextField label={t('fund.reverseReason')} value={reason} onChange={setReason} />
          <Button variant="secondary" isDisabled={!reason.trim()} isPending={change.busy} onPress={() => act('reverse')}>{t('fund.act.reverse')}</Button>
        </div>
      )}
      <StaleNote query={detail} />
      {change.problem && <Banner tone="danger">{change.problem}</Banner>}
      {editing && <BaseDialog companyId={companyId} year={y} onClose={() => setEditing(false)} />}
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
