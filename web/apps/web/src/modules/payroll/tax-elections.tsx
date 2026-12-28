// Tax elections and the taxpayer class (slice S1.54 part d, gaps G11 and G12; FR-HRM-PAY-17 to -19, FR-XM-32, GHR-06): payroll records an employee's written election with the proof and the
// earlier years' figures; a second person verifies or rejects it (never the one who recorded it); the class recorded for each tax year is listed with its inputs and can be evaluated
// again on request. Whether an election is offered, the years it needs and the class test are the tax rule's (server) rules; this screen shows what the server answered.
import { useMemo, useRef, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, Tabs, TextField, useToast, type Option } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, lost, unclear } from '../../api/client';
import { PROOF_ACCEPT, PROOF_OWNER, proofFilesApi } from '../../api/attendance-requests';
import { electionsApi, type Election } from '../../api/funds';
import { companyName, useShell } from '../../shell/context';
import { EmploymentPicker } from '../hrm/performance-pickers';
import { StaleNote, useChange } from '../../app/answer';
import { useFundShown, useServerWords } from './funds';
import './funds-messages';
import './runs.css';

const KEY = ['hrm', 'tax-elections'];
const KINDS = ['arrears_earlier_years', 'loss_of_employment'] as const;

export default function TaxElectionsScreen() {
  const { t } = useText();
  const { me, can, activeCompany } = useShell();
  const { locale } = useLocaleSettings();
  const readable = useMemo(() => me.companies.filter((c) => can('hrm.tax_elections.read', c.id) || can('hrm.taxpayer_class_records.read', c.id)), [me.companies, can]);
  const [picked, setPicked] = useState<string | null>(null);
  const companyId = picked ?? readable.find((c) => c.id === activeCompany?.id)?.id ?? readable.find((c) => c.id === me.defaultCompanyId)?.id ?? readable[0]?.id ?? null;
  if (!companyId) return <div className="erp-page"><PageHeader title={t('tel.title')} /><ErrorPanel level={1} message={t('tel.denied')} /></div>;
  const tabs = [
    ...(can('hrm.tax_elections.read', companyId) ? [{ id: 'elections', title: t('tel.tab.elections'), content: <Elections companyId={companyId} /> }] : []),
    ...(can('hrm.taxpayer_class_records.read', companyId) ? [{ id: 'classes', title: t('tel.tab.classes'), content: <Classes companyId={companyId} /> }] : []),
  ];
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('tel.title')} description={t('tel.description')} />
      {readable.length > 1 && <SelectField label={t('tel.company')} options={readable.map((c) => ({ id: c.id, label: companyName(c, locale), detail: c.code }))} value={companyId} onChange={setPicked} />}
      <Tabs label={t('tel.tabs')} tabs={tabs} />
    </div>
  );
}

function Failed({ error, retry }: { error: unknown; retry: () => unknown }) {
  const { t } = useText();
  const denied = error instanceof ApiProblem && error.status === 403;
  return <ErrorPanel message={denied ? t('tel.denied') : t('tel.error')} reference={error instanceof ApiProblem ? error.reference : null}
    action={denied ? undefined : <Button variant="secondary" onPress={() => { void retry(); }}>{t('tel.retry')}</Button>} />;
}

function Elections({ companyId }: { companyId: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const toast = useToast();
  const queryClient = useQueryClient();
  const words = useServerWords('tel');
  const shown = useFundShown();
  const reread = () => queryClient.invalidateQueries({ queryKey: KEY });
  const change = useChange(words, reread);
  const [recording, setRecording] = useState(false);
  const [reason, setReason] = useState('');
  const list = useQuery({ queryKey: [...KEY, 'queue', companyId], queryFn: ({ signal }) => electionsApi.queue(companyId, null, signal) });
  const act = ({ e, action }: { e: Election; action: 'verify' | 'reject' | 'withdraw' }) => {
    void change.run(() => (action === 'withdraw' ? electionsApi.withdraw(e.id) : electionsApi.decide(e.id, action, action === 'reject' ? reason.trim() : null)), async () => { toast.success(t('tel.done')); await reread(); });
  };
  const verifier = writable && can('hrm.pay.tax.verify', companyId);
  const recorder = writable && can('hrm.tax_elections.record', companyId);
  return (
    <div className="erp-stack">
      {recorder && <div><Button variant="primary" onPress={() => setRecording(true)}>{t('tel.record')}</Button></div>}
      {recording && <Record companyId={companyId} onClose={() => setRecording(false)} />}
      {verifier && <TextField label={t('tel.rejectReason')} value={reason} onChange={setReason} />}
      {change.problem && <Banner tone="danger">{change.problem}</Banner>}
      <StaleNote query={list} />
      {list.isPending ? <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('tel.loading')}</span></>
        : list.data === undefined || lost(list) ? <Failed error={list.error} retry={list.refetch} />
        : list.data.items.length === 0 ? <EmptyState title={t('tel.empty')} />
        : (
          <ScrollRegion label={t('tel.elections')}>
            <table className="erp-table erp-run-table">
              <caption className="erp-visually-hidden">{t('tel.elections')}</caption>
              <thead><tr><th scope="col">{t('tel.col.employee')}</th><th scope="col">{t('tel.col.year')}</th><th scope="col">{t('tel.col.kind')}</th><th scope="col">{t('tel.col.status')}</th><th scope="col">{t('tel.col.years')}</th><th scope="col"><span className="erp-visually-hidden">{t('tel.col.actions')}</span></th></tr></thead>
              <tbody>
                {list.data.items.map((e) => (
                  <tr key={e.id}>
                    <th scope="row">{e.employeeNo ?? ''}</th>
                    <td>{e.taxYear}</td>
                    <td>{t(`tel.kind.${e.kind}` as MessageKey)}</td>
                    <td>{t(`tel.status.${e.status}` as MessageKey)}{e.decisionReason ? ` · ${e.decisionReason}` : ''}</td>
                    <td>{e.amountsShown ? e.years.map((y) => `${y.taxYear}: ${shown.money(y.taxableIncome, e.currencyCode)}${y.tax ? ` / ${shown.money(y.tax, e.currencyCode)}` : ''}`).join('; ') : t('tel.hidden')}</td>
                    <td className="erp-row">
                      {e.status === 'recorded' && verifier && e.canDecide && <Button variant="primary" isPending={change.busy} aria-label={`${t('tel.verify')} ${e.employeeNo ?? ''}`} onPress={() => act({ e, action: 'verify' })}>{t('tel.verify')}</Button>}
                      {e.status === 'recorded' && verifier && e.canDecide && <Button variant="secondary" isDisabled={!reason.trim()} isPending={change.busy} aria-label={`${t('tel.reject')} ${e.employeeNo ?? ''}`} onPress={() => act({ e, action: 'reject' })}>{t('tel.reject')}</Button>}
                      {e.status === 'recorded' && recorder && <Button variant="secondary" isPending={change.busy} aria-label={`${t('tel.withdraw')} ${e.employeeNo ?? ''}`} onPress={() => act({ e, action: 'withdraw' })}>{t('tel.withdraw')}</Button>}
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
        )}
    </div>
  );
}

interface YearRow { year: string; income: string; tax: string }

function Record({ companyId, onClose }: { companyId: string; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const words = useServerWords('tel');
  const input = useRef<HTMLInputElement>(null);
  const [employment, setEmployment] = useState<Option | null>(null);
  const [taxYear, setTaxYear] = useState('');
  const [kind, setKind] = useState<string | null>(KINDS[0]);
  const [rows, setRows] = useState<YearRow[]>([{ year: '', income: '', tax: '' }]);
  const [files, setFiles] = useState<string[]>([]);
  const [notUploaded, setNotUploaded] = useState<string | null>(null);
  const reread = () => queryClient.invalidateQueries({ queryKey: KEY });
  const change = useChange(words, reread);
  const record = () => {
    void change.run(() => electionsApi.record(employment?.id ?? '', {
      taxYear: Number(taxYear), kind: kind ?? KINDS[0], fileIds: files, note: null,
      years: rows.filter((r) => r.year.trim() !== '').map((r) => ({ taxYear: Number(r.year), taxableIncome: r.income.trim(), tax: r.tax.trim() === '' ? null : r.tax.trim() })),
    }), async () => { toast.success(t('tel.done')); onClose(); await reread(); });
  };
  const upload = async (list: FileList | null) => {
    if (!employment) return;
    setNotUploaded(null);
    const ids: string[] = [];
    for (const file of Array.from(list ?? [])) {
      try { ids.push((await proofFilesApi.upload(PROOF_OWNER.taxElection, employment.id, file)).id); } catch (e) { setNotUploaded(unclear(e) ? t('fund.proofFailed', { file: file.name }) : words(e)); }
    }
    setFiles((now) => [...now, ...ids]);
  };
  const set = (i: number, part: Partial<YearRow>) => setRows((now) => now.map((r, n) => (n === i ? { ...r, ...part } : r)));
  return (
    <Dialog title={t('tel.record')} isOpen onOpenChange={(open) => { if (!open && !change.busy) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" isDisabled={change.busy} onPress={onClose}>{t('fund.cancel')}</Button>
          <Button variant="primary" isPending={change.busy} isDisabled={!employment || !/^\d{4}$/.test(taxYear) || files.length === 0} onPress={record}>{t('fund.save')}</Button>
        </>
      )}>
      <EmploymentPicker companyId={companyId} label={t('tel.col.employee')} value={employment} onChange={setEmployment} isRequired />
      <TextField label={t('tel.col.year')} inputMode="numeric" value={taxYear} onChange={setTaxYear} isRequired />
      <SelectField label={t('tel.col.kind')} options={KINDS.map((k) => ({ id: k, label: t(`tel.kind.${k}` as MessageKey) }))} value={kind} onChange={setKind} />
      {rows.map((r, i) => (
        <div className="erp-row" key={i}>
          <TextField label={t('tel.earlierYear', { n: i + 1 })} inputMode="numeric" value={r.year} onChange={(v) => set(i, { year: v })} />
          <TextField label={t('tel.income')} inputMode="text" value={r.income} onChange={(v) => set(i, { income: v })} />
          <TextField label={t('tel.tax')} inputMode="text" value={r.tax} onChange={(v) => set(i, { tax: v })} />
        </div>
      ))}
      {rows.length < 10 && <div><Button variant="secondary" onPress={() => setRows((now) => [...now, { year: '', income: '', tax: '' }])}>{t('tel.addYear')}</Button></div>}
      <div className="erp-row">
        <Button variant="secondary" isDisabled={!employment} onPress={() => input.current?.click()}>{t('fund.proof')}</Button>
        <span className="erp-muted">{t('fund.proofCount', { count: files.length })}</span>
        <input ref={input} type="file" multiple accept={PROOF_ACCEPT} hidden aria-hidden="true" tabIndex={-1} data-testid="election-proof-input" onChange={(e) => { void upload(e.target.files); }} />
      </div>
      {notUploaded && <Banner tone="danger">{notUploaded}</Banner>}
      {change.problem && <Banner tone="danger">{change.problem}</Banner>}
    </Dialog>
  );
}

function Classes({ companyId }: { companyId: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const toast = useToast();
  const queryClient = useQueryClient();
  const words = useServerWords('tel');
  const shown = useFundShown();
  const reread = () => queryClient.invalidateQueries({ queryKey: KEY });
  const change = useChange(words, reread);
  const list = useQuery({ queryKey: [...KEY, 'classes', companyId], queryFn: ({ signal }) => electionsApi.classes(companyId, signal) });
  const evaluate = () => {
    void change.run(() => electionsApi.evaluate(companyId), async (answer) => { toast.success(t('tel.evaluated', { count: answer.items.length })); await reread(); });
  };
  return (
    <div className="erp-stack">
      {writable && can('hrm.taxpayer_class_records.evaluate', companyId) && <div><Button variant="secondary" isPending={change.busy} onPress={evaluate}>{t('tel.evaluate')}</Button></div>}
      {change.problem && <Banner tone="danger">{change.problem}</Banner>}
      <StaleNote query={list} />
      {list.isPending ? <Skeleton lines={4} />
        : list.data === undefined || lost(list) ? <Failed error={list.error} retry={list.refetch} />
        : list.data.items.length === 0 ? <EmptyState title={t('tel.classesEmpty')} />
        : (
          <ScrollRegion label={t('tel.classes')}>
            <table className="erp-table erp-run-table">
              <caption className="erp-visually-hidden">{t('tel.classes')}</caption>
              <thead><tr><th scope="col">{t('tel.col.employee')}</th><th scope="col">{t('tel.col.year')}</th><th scope="col">{t('tel.col.class')}</th><th scope="col">{t('tel.col.basis')}</th><th scope="col">{t('tel.col.salary')}</th><th scope="col">{t('tel.col.other')}</th><th scope="col">{t('tel.col.share')}</th><th scope="col">{t('tel.col.threshold')}</th></tr></thead>
              <tbody>
                {list.data.items.map((r) => (
                  <tr key={r.id}>
                    <th scope="row">{r.employeeNo ?? ''}</th>
                    <td>{r.taxYear}</td>
                    <td>{r.classCode}{r.current ? ` · ${t('tel.current')}` : ''}</td>
                    <td>{t(`tel.basis.${r.basis}` as MessageKey)} · {shown.day(r.createdAt)}</td>
                    <td>{r.amountsShown ? shown.money(r.salaryIncome, r.currencyCode) : t('tel.hidden')}</td>
                    <td>{r.amountsShown ? shown.money(r.otherIncome, r.currencyCode) : t('tel.hidden')}</td>
                    <td>{r.amountsShown ? r.salaryShare : t('tel.hidden')}</td>
                    <td>{r.comparison} {r.threshold}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
        )}
    </div>
  );
}
