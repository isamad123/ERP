// Returns and tax certificates (slice S1.46b Build items 5 and 6; FR-HRM-CPL-02, CPL-05): a return is made from a return template over locked pay runs, the list keeps every version, the file is
// downloaded as stored; tax certificates of a tax year are asked for in bulk (a background job) and listed with the "provisional" mark. Everything shown comes from the server (rights, data scope, the
// salary class); the screen holds no layout, rate or deadline.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, Dialog, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, StatusChip, TextAreaField, TextField, useToast } from '@erp/ui';
import { formatInteger, formatMoney, useText } from '@erp/i18n';
import { complianceApi } from '../../api/compliance';
import { returnsApi, type StatutoryReturn, type TaxCertificate } from '../../api/returns';
import { useShell } from '../../shell/context';
import { textIn } from './compliance-model';
import { useDateText, useRefusal } from './compliance-common';
import { saveFile } from './payslips-support';

const RETURNS_KEY = ['hrm', 'compliance', 'returns'] as const;
const CERTIFICATES_KEY = ['hrm', 'compliance', 'tax-certificates'] as const;

export function ReturnsTab() {
  const { t } = useText();
  const { can, writable, activeCompany } = useShell();
  const refusal = useRefusal();
  const toast = useToast();
  const text = useDateText();
  const [making, setMaking] = useState(false);
  const [superseded, setSuperseded] = useState(false);
  const list = useQuery({ queryKey: [...RETURNS_KEY, activeCompany?.id, superseded], queryFn: ({ signal }) => returnsApi.list({ companyId: activeCompany?.id, includeSuperseded: superseded }, signal) });
  const download = useMutation({
    mutationFn: async (x: StatutoryReturn) => saveFile(await returnsApi.file(x.id), `${x.returnCode}-${x.periodLabel}-v${x.versionNo}`),
    onSuccess: () => toast.success(t('cpl.ret.downloaded')),
    onError: (e) => toast.error(refusal(e)),
  });
  const items = list.data ?? [];
  return (
    <div className="erp-stack">
      <p>{t('cpl.ret.intro')}</p>
      <div className="erp-row erp-wrap">
        {can('hrm.statutory_returns.generate') && <Button variant="primary" isDisabled={!writable} onPress={() => setMaking(true)}>{t('cpl.ret.make')}</Button>}
        <CheckboxField label={t('cpl.ret.superseded')} isSelected={superseded} onChange={setSuperseded} />
      </div>
      {list.isPending && <Skeleton lines={4} />}
      {list.isError && <ErrorPanel title={t('cpl.loadError')} message={refusal(list.error)} action={<Button variant="primary" onPress={() => { void list.refetch(); }}>{t('cpl.retry')}</Button>} />}
      {list.data && items.length === 0 && <EmptyState title={t('cpl.ret.empty')}>{t('cpl.ret.empty.body')}</EmptyState>}
      {items.length > 0 && (
        <ScrollRegion label={t('cpl.ret.region')}>
          <table className="erp-table erp-cpl-table">
            <caption className="erp-visually-hidden">{t('cpl.ret.region')}</caption>
            <thead><tr>
              <th scope="col">{t('cpl.ret.col.code')}</th><th scope="col">{t('cpl.ret.col.period')}</th><th scope="col">{t('cpl.ret.col.version')}</th><th scope="col">{t('cpl.ret.col.runs')}</th>
              <th scope="col">{t('cpl.ret.col.rows')}</th><th scope="col">{t('cpl.ret.col.made')}</th><th scope="col">{t('cpl.col.actions')}</th>
            </tr></thead>
            <tbody>{items.map((x) => (
              <tr key={x.id}>
                <td><bdi>{x.returnCode}</bdi></td>
                <td><bdi>{x.periodLabel}</bdi></td>
                <td>{formatInteger(x.versionNo, text.numbers)}{x.reason ? <> <StatusChip status="pending" label={t('cpl.ret.corrected')} /></> : null}</td>
                <td>{formatInteger(x.sourceRunIds.length, text.numbers)}</td>
                <td>{x.rowCount === null ? '' : formatInteger(x.rowCount, text.numbers)}</td>
                <td>{text.date(x.createdAt.slice(0, 10))}</td>
                <td>{x.hasFile && <Button variant="quiet" isDisabled={download.isPending} onPress={() => download.mutate(x)}>{t('cpl.ret.download')}</Button>}</td>
              </tr>))}
            </tbody>
          </table>
        </ScrollRegion>)}
      {making && <MakeReturnDialog onOpenChange={(open) => { if (!open) setMaking(false); }} />}
    </div>
  );
}

function MakeReturnDialog({ onOpenChange }: { onOpenChange: (open: boolean) => void }) {
  const { t } = useText();
  const { writable, activeCompany } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const text = useDateText();
  const [template, setTemplate] = useState('');
  const [runs, setRuns] = useState<string[]>([]);
  const [period, setPeriod] = useState('');
  const [reason, setReason] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const templates = useQuery({ queryKey: ['hrm', 'compliance', 'templates', 'returns'], queryFn: ({ signal }) => complianceApi.templates(signal) });
  const finals = useQuery({ queryKey: ['hrm', 'compliance', 'final-runs'], queryFn: ({ signal }) => complianceApi.finalRuns(signal) });
  const options = (templates.data ?? []).filter((x) => x.kind === 'return' && x.isActive && (!activeCompany || x.companyId === activeCompany.id));
  const chosen = options.find((x) => x.id === template);
  // S1.62b (review S1.62 finding 3): a held-salary release run is never offered: its salary is reported by the run that held it.
  const available = (finals.data ?? []).filter((r) => r.companyId === chosen?.companyId && r.kind !== 'held_release' && r.kind !== 'early_salary');
  const make = useMutation({
    mutationFn: () => returnsApi.generate({ templateId: template, payRunIds: runs, periodLabel: period.trim(), ...(reason.trim() ? { reason: reason.trim() } : {}) }),
    onSuccess: async () => { toast.success(t('cpl.ret.made')); await queryClient.invalidateQueries({ queryKey: RETURNS_KEY }); onOpenChange(false); },
    onError: (e) => setProblem(refusal(e)),
  });
  return (
    <Dialog title={t('cpl.ret.form.title')} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('cpl.dialog.cancel')}</Button>
        <Button variant="primary" isPending={make.isPending} isDisabled={!writable || !template || runs.length === 0 || period.trim() === ''} onPress={() => make.mutate()}>{t('cpl.ret.form.make')}</Button>
      </>)}>
      {problem && <Banner tone="danger" title={problem}>{null}</Banner>}
      {templates.isPending && <Skeleton lines={2} />}
      {templates.data && options.length === 0 && <Banner tone="info" title={t('cpl.ret.form.noTemplates')}>{null}</Banner>}
      <SelectField label={t('cpl.ret.form.template')} options={[{ id: '', label: t('cpl.run.choose') }, ...options.map((x) => ({ id: x.id, label: `${x.code} · ${textIn(x.name, text.lang)}` }))]} value={template} onChange={(v) => { setTemplate(v); setRuns([]); }} />
      <TextField label={t('cpl.ret.form.period')} help={t('cpl.ret.form.period.help')} isRequired value={period} onChange={setPeriod} maxLength={40} />
      <fieldset className="erp-cpl-columns">
        <legend>{t('cpl.ret.form.runs')}</legend>
        {chosen && finals.isPending && <Skeleton lines={2} />}
        {chosen && finals.data && available.length === 0 && <p>{t('cpl.ret.form.noRuns')}</p>}
        {available.map((r) => <CheckboxField key={r.id} label={`${r.runNo} · ${r.status}`} isSelected={runs.includes(r.id)} onChange={(on) => setRuns((s) => (on ? [...s, r.id] : s.filter((x) => x !== r.id)))} />)}
      </fieldset>
      <TextAreaField label={t('cpl.ret.form.reason')} help={t('cpl.ret.form.reason.help')} value={reason} onChange={setReason} maxLength={500} />
    </Dialog>
  );
}

export function CertificatesTab() {
  const { t, server } = useText();
  const { can, writable, activeCompany: active, me } = useShell();
  const activeCompany = active ?? me.companies[0] ?? null; // the company in view; a person with one company has no switcher
  const refusal = useRefusal();
  const toast = useToast();
  const queryClient = useQueryClient();
  const text = useDateText();
  const [year, setYear] = useState('');
  const [regenerate, setRegenerate] = useState(false);
  const [reason, setReason] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const taxYear = /^\d{4}$/.test(year) ? Number(year) : undefined;
  const list = useQuery({ queryKey: [...CERTIFICATES_KEY, activeCompany?.id, taxYear], queryFn: ({ signal }) => returnsApi.certificates({ companyId: activeCompany?.id, taxYear }, signal) });
  const make = useMutation({
    mutationFn: () => returnsApi.generateCertificates({ companyId: activeCompany?.id ?? '', taxYear: taxYear ?? 0, regenerate, ...(reason.trim() ? { reason: reason.trim() } : {}) }),
    onSuccess: async () => { setProblem(null); toast.success(t('cpl.cert.queued')); await queryClient.invalidateQueries({ queryKey: CERTIFICATES_KEY }); },
    onError: (e) => setProblem(refusal(e)),
  });
  const download = useMutation({
    mutationFn: async (x: TaxCertificate) => saveFile(await returnsApi.certificateFile(x.id), `tax-certificate-${x.taxYear}-v${x.versionNo}.pdf`),
    onError: (e) => toast.error(refusal(e)),
  });
  const items = list.data?.items ?? [];
  const withheld = list.data?.withheld ?? [];
  return (
    <div className="erp-stack">
      <p>{t('cpl.cert.intro')}</p>
      {can('hrm.pay.tax_certificate.generate') && (
        <form className="erp-row erp-wrap" aria-label={t('cpl.cert.make')} onSubmit={(e) => { e.preventDefault(); if (taxYear && activeCompany) make.mutate(); }}>
          <TextField label={t('cpl.cert.year')} help={t('cpl.cert.year.help')} isRequired value={year} onChange={setYear} maxLength={4} />
          <CheckboxField label={t('cpl.cert.regenerate')} isSelected={regenerate} onChange={setRegenerate} />
          {regenerate && <TextAreaField label={t('cpl.ret.form.reason')} value={reason} onChange={setReason} maxLength={500} />}
          <Button variant="primary" type="submit" isPending={make.isPending} isDisabled={!writable || !taxYear || !activeCompany}>{t('cpl.cert.make')}</Button>
        </form>)}
      {problem && <Banner tone="danger" title={problem}>{null}</Banner>}
      {list.isPending && <Skeleton lines={4} />}
      {list.isError && <ErrorPanel title={t('cpl.loadError')} message={refusal(list.error)} action={<Button variant="primary" onPress={() => { void list.refetch(); }}>{t('cpl.retry')}</Button>} />}
      {withheld.length > 0 && (
        <Banner tone="warning" title={t('cpl.cert.withheld', { count: withheld.length })}>
          {[...new Set(withheld.map((x) => x.reason))].map((reason) => <p key={reason}>{server(reason)}</p>)}
          <ul>{withheld.map((x) => <li key={x.employmentId}><bdi>{x.employeeNo ?? ''}</bdi> <bdi>{x.employeeName}</bdi></li>)}</ul>
        </Banner>)}
      {list.data && items.length === 0 && <EmptyState title={t('cpl.cert.empty')}>{t('cpl.cert.empty.body')}</EmptyState>}
      {items.length > 0 && (
        <ScrollRegion label={t('cpl.cert.region')}>
          <table className="erp-table erp-cpl-table">
            <caption className="erp-visually-hidden">{t('cpl.cert.region')}</caption>
            <thead><tr>
              <th scope="col">{t('cpl.cert.col.employee')}</th><th scope="col">{t('cpl.cert.col.year')}</th><th scope="col">{t('cpl.cert.col.version')}</th><th scope="col">{t('cpl.cert.col.taxable')}</th>
              <th scope="col">{t('cpl.cert.col.tax')}</th><th scope="col">{t('cpl.cert.col.made')}</th><th scope="col">{t('cpl.col.actions')}</th>
            </tr></thead>
            <tbody>{items.map((x) => (
              <tr key={x.id}>
                <td><bdi>{x.employeeNo ?? ''}</bdi> <bdi>{x.employeeName}</bdi></td>
                <td>{x.taxYear}{x.provisional ? <> <StatusChip status="pending" label={t('cpl.cert.provisional')} /></> : null}</td>
                <td>{formatInteger(x.versionNo, text.numbers)}</td>
                <td>{x.figures ? <bdi>{formatMoney(x.figures.taxableIncome, x.figures.currency, text.lang, text.numbers)}</bdi> : <span aria-label={t('cpl.cert.hidden')}>—</span>}</td>
                <td>{x.figures ? <bdi>{formatMoney(x.figures.taxDeducted, x.figures.currency, text.lang, text.numbers)}</bdi> : <span aria-label={t('cpl.cert.hidden')}>—</span>}</td>
                <td>{text.date(x.createdAt.slice(0, 10))}</td>
                <td><Button variant="quiet" isDisabled={download.isPending} onPress={() => download.mutate(x)}>{t('cpl.ret.download')}</Button></td>
              </tr>))}
            </tbody>
          </table>
        </ScrollRegion>)}
    </div>
  );
}
